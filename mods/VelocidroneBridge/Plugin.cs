using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using Assets;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Photon.Pun;
using Rewired;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace VelocidroneBridge
{
    /// <summary>
    /// BepInEx 5 plugin giving VelociDrone full parity with miniflight's AIGP & Liftoff runners:
    ///   - Auto-launches directly into any requested scenery/track + quad from MINIFLIGHT_* env vars.
    ///   - Exports catalog lists (tracks/sceneries/quads) and live 3D gate geometry (exact BoxCollider poses & sizes).
    ///   - Streams high-rate FixedUpdate binary UDP telemetry to 127.0.0.1:MINIFLIGHT_VD_TELEM_PORT.
    ///   - Accepts direct UDP stick/arm/disarm/reset commands on 127.0.0.1:MINIFLIGHT_CONTROL_PORT
    ///     injected into Assets.Receiver.Update() (zero vgamepad, zero window focus, headless ready).
    ///   - Publishes native race state JSONL (gate centers, GO, gate index, lap, finish, collisions).
    ///   - Automatically mutes audio in headless / -batchmode or when MINIFLIGHT_MUTE=1.
    /// Completely dormant unless at least one MINIFLIGHT_* env var is set.
    /// </summary>
    [BepInPlugin("com.miniflight.velocidrone.bridge", "Miniflight VelociDrone Bridge", "0.1.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;
        internal static Plugin Instance;

        // Control wire protocol (21 bytes, identical to MiniflightBridge for Liftoff):
        //   magic(1) + seq(2) + cmd(1) + roll(4) + pitch(4) + yaw(4) + throttle(4) + flags(1)
        private const byte CtrlMagic = 0x4D; // 'M'
        private const int CtrlPacketSize = 21;
        private const byte CmdSticks = 1;
        private const byte CmdArm = 2;
        private const byte CmdDisarm = 3;
        private const byte CmdReset = 4;
        private const byte CmdPing = 5;
        private const byte FlagArmed = 1 << 0;

        // Telemetry wire protocol (88 bytes, little-endian):
        //   magic(1='V') + flags(1) + seq(2) + sim_time(4)
        //   + pos_unity(12) + quat_xyzw(16) + vel_unity(12) + gyro_local_rad_s(12) + sticks(16)
        //   + accel_local_unity_m_s2(12)
        private const byte TelemMagic = 0x56; // 'V'
        private const int TelemPacketSize = 88;

        // FPV Camera TCP wire protocol (24-byte header + W*H*3 RGB24 bottom-up bytes):
        //   magic(4="VDFR") + seq(u32) + width(u16) + height(u16) + time_ns(i64) + payload_len(u32)
        private const int CamWidth = 640;
        private const int CamHeight = 360;
        private const float CamVerticalFovDeg = 58.715507f; // 2 * atan(180 / 320) -> fx = fy = 320.0
        private static readonly byte[] CamMagic = { (byte)'V', (byte)'D', (byte)'F', (byte)'R' };

        // Environment configuration
        private string _sceneryQuery;
        private string _trackQuery;
        private string _quadQuery;
        private int _requestedLaps;
        private string _raceStatusPath;
        private string _listExportPath;
        private string _gatesExportPath;
        private int _controlPort;
        private int _telemPort;
        private int _camPort;
        private float _camHz = 30f;
        private float _camTiltDeg = 20.0f;
        private bool _autoStartRace;
        private bool _muteAudio;
        private bool _bridgeActive;

        // Direct UDP input state
        internal static readonly object InputLock = new object();
        internal static bool InputOverrideActive;
        internal static float InjectedRoll;
        internal static float InjectedPitch;
        internal static float InjectedYaw;
        internal static float InjectedThrottle = -1.0f;
        internal static bool InjectedArmed;
        internal static long LastCommandTicks;
        private const double FailsafeSeconds = 0.5;

        // Main-thread command queue & UDP sockets
        private readonly ConcurrentQueue<Action> _mainQueue = new ConcurrentQueue<Action>();
        private UdpClient _ctrlUdp;
        private Thread _ctrlThread;
        private UdpClient _telemUdp;
        private IPEndPoint _telemEndpoint;
        private ushort _telemSeq;
        private Vector3 _prevVelWorld;
        private float _prevFixedTime = -1f;
        private volatile bool _running;

        // FPV Camera capture & TCP streamer
        private TcpListener _camListener;
        private Thread _camAcceptThread;
        private Thread _camSendThread;
        private readonly object _camClientLock = new object();
        private TcpClient _camClient;
        private NetworkStream _camStream;
        private volatile bool _camClientConnected;
        private readonly ConcurrentQueue<byte[]> _camQueue = new ConcurrentQueue<byte[]>();
        private readonly AutoResetEvent _camSignal = new AutoResetEvent(false);
        private Camera _fpvCam;
        private RenderTexture _camRt;
        private int _camInFlight;
        private uint _camSeq;
        private float _nextCamCaptureTime;

        // Runtime & scene state
        private static BridgeRunner _runner;
        private Harmony _harmony;
        private StreamWriter _statusWriter;
        private bool _shutdownDone;
        private bool _catalogExported;
        private bool _autoLaunchDone;
        private float _autoLaunchTriggeredAt;
        private bool _autoLaunchFallbackDone;
        private bool _autoStartDone;
        private bool _fmodMuted;
        private bool _gatesExported;
        private bool _gateCentersPublished;
        private float _nextLaunchTryTime;
        private float _nextLaunchLogTime;
        private float _nextCatalogLogTime;
        private float _nextStatusWriteTime;
        private float _sceneLoadedAt;
        private string _activeSceneName = "";

        // Cached references inside flight scene
        private VDroneCtrl _droneCtrl;
        private RaceManager _raceMgr;
        private StartRace _startRace;
        private float _nextRefScanTime;

        // Race observer state
        private bool _raceStarted;
        private bool _raceCompleted;
        private bool _raceValid = true;
        private float _raceStartTime;
        private float _raceFinishTime;
        private int _activeGateIndex;
        private int _currentLap = 1;
        private int _totalLaps = 1;
        private int _collisionCount;
        private bool _droneArmed;
        private bool _bfInfoLogged;
        private readonly List<CheckPoint> _orderedGates = new List<CheckPoint>();

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            _sceneryQuery = System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_SCENERY");
            _trackQuery = System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_TRACK");
            _quadQuery = System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_QUAD");
            int.TryParse(System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_LAPS"), out _requestedLaps);
            _raceStatusPath = System.Environment.GetEnvironmentVariable("MINIFLIGHT_RACE_STATUS_FILE");
            _listExportPath = System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_LIST_FILE");
            _gatesExportPath = System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_EXPORT_GATES_FILE");
            int.TryParse(System.Environment.GetEnvironmentVariable("MINIFLIGHT_CONTROL_PORT"), out _controlPort);
            int.TryParse(System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_TELEM_PORT"), out _telemPort);
            int.TryParse(System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_CAM_PORT"), out _camPort);
            if (float.TryParse(System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_CAM_HZ"), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedHz) && parsedHz > 0f)
                _camHz = Mathf.Clamp(parsedHz, 1f, 60f);
            if (float.TryParse(System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_CAM_TILT_DEG"), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedTilt))
                _camTiltDeg = parsedTilt;
            _autoStartRace = System.Environment.GetEnvironmentVariable("MINIFLIGHT_VD_AUTO_START") == "1";
            _muteAudio = System.Environment.GetEnvironmentVariable("MINIFLIGHT_MUTE") == "1" || Application.isBatchMode;

            _bridgeActive = !string.IsNullOrEmpty(_sceneryQuery)
                || !string.IsNullOrEmpty(_trackQuery)
                || !string.IsNullOrEmpty(_quadQuery)
                || !string.IsNullOrEmpty(_raceStatusPath)
                || !string.IsNullOrEmpty(_listExportPath)
                || !string.IsNullOrEmpty(_gatesExportPath)
                || _controlPort > 0
                || _telemPort > 0
                || _camPort > 0;

            if (!_bridgeActive)
            {
                Log.LogInfo("Dormant (no MINIFLIGHT_* env vars set).");
                return;
            }

            Application.runInBackground = true;
            if (_muteAudio) AudioListener.volume = 0f;

            Log.LogInfo(
                $"Active: scenery={_sceneryQuery} track={_trackQuery} quad={_quadQuery} laps={_requestedLaps} " +
                $"autoStart={_autoStartRace} mute={_muteAudio} ctrlPort={_controlPort} telemPort={_telemPort} camPort={_camPort} " +
                $"status={_raceStatusPath} listOut={_listExportPath} gatesOut={_gatesExportPath}");

            if (!string.IsNullOrEmpty(_raceStatusPath))
            {
                try
                {
                    var dir = Path.GetDirectoryName(_raceStatusPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    _statusWriter = new StreamWriter(
                        new FileStream(_raceStatusPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                        new UTF8Encoding(false))
                    {
                        AutoFlush = true
                    };
                }
                catch (Exception ex)
                {
                    Log.LogError($"Failed to open race status file {_raceStatusPath}: {ex}");
                }
            }

            if (_telemPort > 0)
            {
                _telemUdp = new UdpClient();
                _telemEndpoint = new IPEndPoint(IPAddress.Loopback, _telemPort);
                Log.LogInfo($"UDP telemetry streaming enabled -> 127.0.0.1:{_telemPort}");
            }

            _harmony = new Harmony("com.miniflight.velocidrone.bridge");
            ApplyHarmonyPatches();

            if (_controlPort > 0)
            {
                InputOverrideActive = true;
                StartControlServer(_controlPort);
            }

            if (_camPort > 0)
            {
                StartCameraServer(_camPort);
            }

            SceneManager.sceneLoaded += OnSceneLoaded;
            Application.quitting += Shutdown;
            EnsureRunner();
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            Log?.LogInfo($"Scene loaded: '{scene.name}' (mode={mode})");
            if (Instance != null)
            {
                Instance._activeSceneName = scene.name ?? "";
                Instance._sceneLoadedAt = Time.realtimeSinceStartup;
                Instance._droneCtrl = null;
                Instance._fpvCam = null;
                Instance._prevFixedTime = -1f;
                Instance._raceMgr = null;
                Instance._startRace = null;
                Instance._gateCentersPublished = false;
                Instance._gatesExported = false;
                Instance._autoStartDone = false;
                Instance._orderedGates.Clear();
                if (Instance._muteAudio) AudioListener.volume = 0f;
            }
            EnsureRunner();
        }

        internal static void EnsureRunner()
        {
            if (_runner != null) return;
            var go = new GameObject("VelocidroneBridgeRunner");
            go.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(go);
            _runner = go.AddComponent<BridgeRunner>();
            Log?.LogInfo("Created persistent VelocidroneBridgeRunner.");
        }

        private void Shutdown()
        {
            if (_shutdownDone) return;
            _shutdownDone = true;
            _running = false;
            SceneManager.sceneLoaded -= OnSceneLoaded;
            try { _ctrlUdp?.Close(); } catch { }
            try { _telemUdp?.Close(); } catch { }
            try { _camListener?.Stop(); } catch { }
            try { _camSignal.Set(); } catch { }
            lock (_camClientLock)
            {
                try { _camStream?.Close(); } catch { }
                try { _camClient?.Close(); } catch { }
                _camStream = null;
                _camClient = null;
                _camClientConnected = false;
            }
            if (_camRt != null)
            {
                try { _camRt.Release(); Destroy(_camRt); } catch { }
                _camRt = null;
            }
            try { _statusWriter?.Dispose(); } catch { }
            try { _harmony?.UnpatchSelf(); } catch { }
        }

        // ==================== Harmony Patches ====================

        private void ApplyHarmonyPatches()
        {
            try
            {
                var bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

                // 1. Direct stick injection into Assets.Receiver.Update() (bypasses joystickCount & calibration).
                if (_controlPort > 0)
                {
                    PatchPostfix(typeof(Receiver).GetMethod("Update", bf), typeof(InputPatches), nameof(InputPatches.ReceiverUpdatePostfix));
                    PatchPostfix(typeof(Player).GetMethod("GetAxis", new[] { typeof(string) }), typeof(InputPatches), nameof(InputPatches.RewiredGetAxisPostfix));
                }

                // 2. Native race lifecycle hooks.
                PatchPostfix(typeof(DroneControlNetwork).GetMethod("RaceStart", bf), typeof(RacePatches), nameof(RacePatches.RaceStartPostfix));
                PatchPostfix(typeof(DroneControlNetwork).GetMethod("RaceFinish", bf), typeof(RacePatches), nameof(RacePatches.RaceFinishPostfix));
                PatchPostfix(typeof(DroneControlNetwork).GetMethod("SetLastPassedGate", bf), typeof(RacePatches), nameof(RacePatches.SetLastPassedGatePostfix));
                PatchPostfix(typeof(DroneControlNetwork).GetMethod("crashReset", bf), typeof(RacePatches), nameof(RacePatches.CrashPostfix));
                PatchPostfix(typeof(RaceManager).GetMethod("crashDuringRace", bf), typeof(RacePatches), nameof(RacePatches.CrashPostfix));
                PatchPostfix(typeof(RaceManager).GetMethod("RaceFinished", bf), typeof(RacePatches), nameof(RacePatches.RaceFinishPostfix));
                PatchPostfix(typeof(LapText).GetMethod("updateLap", bf), typeof(RacePatches), nameof(RacePatches.UpdateLapPostfix));
                PatchPostfix(typeof(StartRace).GetMethod("raceFinished", bf), typeof(RacePatches), nameof(RacePatches.RaceFinishPostfix));

                Log.LogInfo("Harmony patches applied.");
            }
            catch (Exception ex)
            {
                Log.LogError($"Harmony patch setup failed: {ex}");
            }
        }

        private void PatchPostfix(MethodInfo target, Type patchType, string patchMethodName)
        {
            if (target == null)
            {
                Log.LogWarning($"Patch target missing for {patchMethodName}");
                return;
            }
            var postfix = patchType.GetMethod(patchMethodName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            _harmony.Patch(target, postfix: new HarmonyMethod(postfix));
        }

        // ==================== Per-Frame & Physics Ticks ====================

        internal void Tick()
        {
            if (!_bridgeActive) return;

            if (_muteAudio)
            {
                if (AudioListener.volume != 0f) AudioListener.volume = 0f;
                if (!_fmodMuted) TryMuteFmod();
            }

            while (_mainQueue.TryDequeue(out var act))
            {
                try { act(); }
                catch (Exception ex) { Log.LogError($"Main-thread action error: {ex}"); }
            }

            float now = Time.realtimeSinceStartup;

            // Failsafe sticks if control packets stop arriving.
            if (InputOverrideActive)
            {
                lock (InputLock)
                {
                    if (LastCommandTicks > 0)
                    {
                        double age = (Stopwatch.GetTimestamp() - LastCommandTicks) / (double)Stopwatch.Frequency;
                        if (age > FailsafeSeconds)
                        {
                            InjectedRoll = 0f;
                            InjectedPitch = 0f;
                            InjectedYaw = 0f;
                            InjectedThrottle = -1f;
                        }
                    }
                }
            }

            // Export track/scenery/quad catalog if requested.
            if (!_catalogExported && !string.IsNullOrEmpty(_listExportPath))
            {
                TryExportCatalog();
            }

            // Auto-launch from MainMenu into requested scenery/track/quad.
            if (!_autoLaunchDone && (!string.IsNullOrEmpty(_trackQuery) || !string.IsNullOrEmpty(_sceneryQuery) || !string.IsNullOrEmpty(_quadQuery)))
            {
                if (now >= _nextLaunchTryTime)
                {
                    _nextLaunchTryTime = now + 0.5f;
                    if (TryAutoLaunch(now))
                    {
                        _autoLaunchDone = true;
                        _autoLaunchTriggeredAt = now;
                    }
                }
            }
            else if (_autoLaunchDone && !_autoLaunchFallbackDone && _activeSceneName == "MainMenu" && (now - _autoLaunchTriggeredAt) >= 3.0f)
            {
                _autoLaunchFallbackDone = true;
                try
                {
                    var sm = GetSceneriesManager();
                    Log.LogInfo($"Still on MainMenu 3s after onSelectSceneryClick (selected='{sm?.getSelectedScenery()}', offline={PhotonNetwork.OfflineMode}, state={PhotonNetwork.NetworkClientState}); forcing OfflineMode CreateRoom...");
                    if (PhotonNetwork.IsConnected && !PhotonNetwork.OfflineMode)
                        PhotonNetwork.Disconnect();
                    PhotonNetwork.OfflineMode = true;
                    PhotonNetwork.CreateRoom("SinglePlayerRoom");
                }
                catch (Exception ex)
                {
                    Log.LogWarning($"OfflineMode CreateRoom fallback failed: {ex.Message}");
                }
            }

            // Scan for in-flight components once out of splash/menu.
            if (now >= _nextRefScanTime)
            {
                _nextRefScanTime = now + 0.5f;
                RefreshFlightRefs();
            }

            // Once track is loaded inside flight scene: export gates, configure laps, auto-start race.
            if (_raceMgr != null && _raceMgr.getInitialTrackLoaded())
            {
                if (_orderedGates.Count == 0)
                    CollectOrderedGates();

                if (!_autoStartDone && _autoStartRace && _droneCtrl != null && (now - _sceneLoadedAt) >= 1.5f)
                {
                    _autoStartDone = true;
                    TryStartRace();
                }

                // When exporting gates in autoStart mode, wait until RaceStart teleports the quad to the exact race start pad!
                if (!_gatesExported && !string.IsNullOrEmpty(_gatesExportPath) && _droneCtrl != null)
                {
                    if (!_autoStartRace || _raceStarted)
                        ExportGatesJson();
                }
            }

            // Publish race-status.jsonl every 50 ms.
            if (_statusWriter != null && now >= _nextStatusWriteTime)
            {
                _nextStatusWriteTime = now + 0.05f;
                ObserveAndWriteRaceStatus();
            }
        }

        internal void PhysicsTick()
        {
            if (!_bridgeActive || _telemUdp == null) return;
            var vd = _droneCtrl;
            if (vd == null) return;

            var rb = vd.GetComponent<Rigidbody>();
            if (rb == null) return;
            Vector3 pos = rb.position;
            Quaternion rot = rb.rotation;
            Vector3 vel = rb.velocity;
            Vector3 localOmega = Quaternion.Inverse(rot) * rb.angularVelocity; // Unity local rad/s

            // True specific force in Unity local axes: f_local = R^T * (a_world - g_world).
            float ft = Time.fixedTime;
            Vector3 aWorld = Vector3.zero;
            if (_prevFixedTime >= 0f)
            {
                float dt = ft - _prevFixedTime;
                if (dt > 1e-4f && dt < 0.25f)
                    aWorld = (vel - _prevVelWorld) / dt;
            }
            _prevVelWorld = vel;
            _prevFixedTime = ft;
            Vector3 localSpecificForce = Quaternion.Inverse(rot) * (aWorld - Physics.gravity);

            bool armed = vd.bf != null && vd.bf.getArmed();
            _droneArmed = armed;

            float rxThr, rxRoll, rxPitch, rxYaw;
            lock (InputLock)
            {
                rxThr = InjectedThrottle;
                rxRoll = InjectedRoll;
                rxPitch = InjectedPitch;
                rxYaw = InjectedYaw;
            }

            byte[] buf = new byte[TelemPacketSize];
            buf[0] = TelemMagic;
            buf[1] = (byte)((armed ? 1 : 0) | (_raceStarted ? 2 : 0) | (_raceCompleted ? 4 : 0));
            WriteU16(buf, 2, ++_telemSeq);
            WriteF32(buf, 4, ft);
            WriteF32(buf, 8, pos.x);
            WriteF32(buf, 12, pos.y);
            WriteF32(buf, 16, pos.z);
            WriteF32(buf, 20, rot.x);
            WriteF32(buf, 24, rot.y);
            WriteF32(buf, 28, rot.z);
            WriteF32(buf, 32, rot.w);
            WriteF32(buf, 36, vel.x);
            WriteF32(buf, 40, vel.y);
            WriteF32(buf, 44, vel.z);
            WriteF32(buf, 48, localOmega.x);
            WriteF32(buf, 52, localOmega.y);
            WriteF32(buf, 56, localOmega.z);
            WriteF32(buf, 60, rxRoll);
            WriteF32(buf, 64, rxPitch);
            WriteF32(buf, 68, rxYaw);
            WriteF32(buf, 72, rxThr);
            WriteF32(buf, 76, localSpecificForce.x);
            WriteF32(buf, 80, localSpecificForce.y);
            WriteF32(buf, 84, localSpecificForce.z);

            try { _telemUdp.Send(buf, buf.Length, _telemEndpoint); }
            catch { }
        }

        internal void LateTick()
        {
            if (!_bridgeActive || _camPort <= 0 || !_camClientConnected) return;
            if (_droneCtrl == null) return;

            float now = Time.realtimeSinceStartup;
            if (now < _nextCamCaptureTime) return;
            if (_camInFlight >= 2) return;

            EnsureFpvCamera();
            if (_fpvCam == null || _camRt == null) return;

            _nextCamCaptureTime = now + (1.0f / _camHz);
            _fpvCam.Render();

            uint seq = ++_camSeq;
            long timeNs = (long)(Time.timeAsDouble * 1e9);
            _camInFlight++;
            AsyncGPUReadback.Request(_camRt, 0, TextureFormat.RGB24, req =>
            {
                _camInFlight = Math.Max(0, _camInFlight - 1);
                if (req.hasError || !_camClientConnected) return;
                var raw = req.GetData<byte>();
                int n = raw.Length;
                byte[] pkt = new byte[24 + n];
                Buffer.BlockCopy(CamMagic, 0, pkt, 0, 4);
                WriteU32(pkt, 4, seq);
                WriteU16(pkt, 8, (ushort)CamWidth);
                WriteU16(pkt, 10, (ushort)CamHeight);
                WriteI64(pkt, 12, timeNs);
                WriteU32(pkt, 20, (uint)n);
                EnqueueCameraPacket(pkt, raw);
            });
        }

        private void EnqueueCameraPacket(byte[] headerPkt, Unity.Collections.NativeArray<byte> raw)
        {
            byte[] pixels = raw.ToArray();
            Buffer.BlockCopy(pixels, 0, headerPkt, 24, pixels.Length);
            while (_camQueue.Count >= 3) _camQueue.TryDequeue(out _);
            _camQueue.Enqueue(headerPkt);
            _camSignal.Set();
        }

        private void EnsureFpvCamera()
        {
            if (_fpvCam != null && _camRt != null) return;
            if (_droneCtrl == null) return;

            if (_camRt == null)
            {
                _camRt = new RenderTexture(CamWidth, CamHeight, 24, RenderTextureFormat.ARGB32)
                {
                    name = "MiniflightFpvRT",
                    antiAliasing = 1,
                };
                _camRt.Create();
            }

            var camGo = new GameObject("MiniflightAigpFpvCam");
            camGo.transform.SetParent(_droneCtrl.transform, false);
            // Match AIGP Spec §3.8 + mf_pilot/calibration.json extrinsic:
            //   r_bc_m FRD = [0.0901, 0.0018, -0.0198] -> Unity (right=0.0018, up=0.0198, fwd=0.0901)
            //   tilt = +20 deg UP -> Unity local Euler (-20, 0, 0).
            camGo.transform.localPosition = new Vector3(0.0018f, 0.0198f, 0.0901f);
            camGo.transform.localRotation = Quaternion.Euler(-_camTiltDeg, 0f, 0f);

            var cam = camGo.AddComponent<Camera>();
            cam.enabled = false; // Manual Render() only
            cam.targetTexture = _camRt;
            cam.fieldOfView = CamVerticalFovDeg;
            cam.aspect = (float)CamWidth / CamHeight;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 1000f;
            var mainCam = Camera.main;
            if (mainCam != null)
            {
                cam.clearFlags = mainCam.clearFlags;
                cam.backgroundColor = mainCam.backgroundColor;
                cam.cullingMask = mainCam.cullingMask;
            }
            _fpvCam = cam;
            Log.LogInfo($"Created AIGP-spec FPV camera ({CamWidth}x{CamHeight}, vFOV={CamVerticalFovDeg:F3} deg, tilt=+{_camTiltDeg:F1} deg).");
        }

        private void StartCameraServer(int port)
        {
            try
            {
                _running = true;
                _camListener = new TcpListener(IPAddress.Loopback, port);
                _camListener.Start();
                _camAcceptThread = new Thread(CameraAcceptLoop) { IsBackground = true, Name = "VelocidroneCamAccept" };
                _camAcceptThread.Start();
                _camSendThread = new Thread(CameraSendLoop) { IsBackground = true, Name = "VelocidroneCamSend" };
                _camSendThread.Start();
                Log.LogInfo($"FPV camera TCP streamer listening on 127.0.0.1:{port} ({CamWidth}x{CamHeight} @{_camHz:F0}Hz)");
            }
            catch (Exception ex)
            {
                Log.LogError($"Failed to start FPV camera TCP server on port {port}: {ex.Message}");
            }
        }

        private void CameraAcceptLoop()
        {
            while (_running)
            {
                try
                {
                    var client = _camListener.AcceptTcpClient();
                    client.NoDelay = true;
                    lock (_camClientLock)
                    {
                        try { _camStream?.Close(); } catch { }
                        try { _camClient?.Close(); } catch { }
                        _camClient = client;
                        _camStream = client.GetStream();
                        _camClientConnected = true;
                    }
                    Log.LogInfo("FPV camera client connected.");
                }
                catch { if (!_running) break; Thread.Sleep(100); }
            }
        }

        private void CameraSendLoop()
        {
            while (_running)
            {
                _camSignal.WaitOne(200);
                while (_camQueue.TryDequeue(out var pkt))
                {
                    NetworkStream stream;
                    lock (_camClientLock) { stream = _camStream; }
                    if (stream == null) continue;
                    try
                    {
                        stream.Write(pkt, 0, pkt.Length);
                    }
                    catch
                    {
                        lock (_camClientLock)
                        {
                            try { _camStream?.Close(); } catch { }
                            try { _camClient?.Close(); } catch { }
                            _camStream = null;
                            _camClient = null;
                            _camClientConnected = false;
                        }
                    }
                }
            }
        }

        private void RefreshFlightRefs()
        {
            if (_droneCtrl == null)
            {
                _droneCtrl = UnityEngine.Object.FindObjectOfType<VDroneCtrl>();
                if (_droneCtrl != null && !_bfInfoLogged)
                {
                    _bfInfoLogged = true;
                    string bfJson = "";
                    try { bfJson = _droneCtrl.bf?.getJsonStr() ?? ""; } catch { }
                    if (bfJson.Length > 300) bfJson = bfJson.Substring(0, 300) + "...";
                    var rb = _droneCtrl.GetComponent<Rigidbody>();
                    Log.LogInfo($"Found VDroneCtrl on '{_droneCtrl.gameObject.name}' (rb={rb != null}, bf={_droneCtrl.bf != null}) bfJson={bfJson}");
                }
            }
            if (_raceMgr == null)
                _raceMgr = UnityEngine.Object.FindObjectOfType<RaceManager>();
            if (_startRace == null)
                _startRace = UnityEngine.Object.FindObjectOfType<StartRace>();
        }

        // ==================== Catalog Export & Auto-Launch ====================

        private static SceneriesManager GetSceneriesManager()
        {
            return SceneriesManager.scn ?? bootstrap.btstrp?.getSceneriesManager();
        }

        private static ModelsManager GetModelsManager()
        {
            return ModelsManager.mdl ?? bootstrap.btstrp?.getModelsManager();
        }

        private void TryExportCatalog()
        {
            var sm = GetSceneriesManager();
            var mm = GetModelsManager();
            var models = mm?.getModelList();
            var allTracks = sm?.getAllTracksList();
            if (allTracks == null || allTracks.Count == 0)
                allTracks = sm?.getTrackListUnprotectedAll();
            if (allTracks == null || allTracks.Count == 0)
                allTracks = sm?.getTrackList();

            float now = Time.realtimeSinceStartup;
            bool inMenuOrFlight = _activeSceneName == "MainMenu" || _activeSceneName == "scene1" || _droneCtrl != null;
            if (!inMenuOrFlight || sm == null || mm == null || (models == null && allTracks == null))
            {
                if (now >= _nextCatalogLogTime)
                {
                    _nextCatalogLogTime = now + 2.0f;
                    Log.LogInfo(
                        $"Catalog waiting: scene='{_activeSceneName}' btstrp={bootstrap.btstrp != null} " +
                        $"sm={sm != null} mm={mm != null} checkTrackList={sm?.checkTrackList()} " +
                        $"models={models?.Count ?? -1} tracks={allTracks?.Count ?? -1}");
                }
                return;
            }

            try
            {
                var sb = new StringBuilder();
                sb.Append("{");

                // Quads
                sb.Append("\"quads\":[");
                var quadItems = new List<string>();
                if (models != null)
                {
                    for (int i = 0; i < models.Count; i++)
                    {
                        var name = mm.getModelNameFromID(i);
                        if (string.IsNullOrEmpty(name) && models[i] != null) name = ExtractTrackName(models[i]);
                        if (!string.IsNullOrEmpty(name))
                            quadItems.Add($"{{\"id\":{i},\"name\":\"{EscapeJson(name)}\"}}");
                    }
                }
                sb.Append(string.Join(",", quadItems));
                sb.Append("],");

                // Tracks
                sb.Append("\"tracks\":[");
                var trackItems = new List<string>();
                if (allTracks != null)
                {
                    foreach (var obj in allTracks)
                    {
                        if (obj == null) continue;
                        var tName = ExtractTrackName(obj);
                        if (string.IsNullOrEmpty(tName)) continue;
                        int tid = ExtractTrackId(sm, obj, tName);
                        int sid = tid > 0 ? sm.getSceneIdFromTrackId(tid) : -1;
                        string sTitle = sid >= 0 ? (sm.getSceneryTitleFromId(sid) ?? "") : "";
                        trackItems.Add($"{{\"id\":{tid},\"name\":\"{EscapeJson(tName)}\",\"scenery_id\":{sid},\"scenery\":\"{EscapeJson(sTitle)}\"}}");
                    }
                }
                sb.Append(string.Join(",", trackItems));
                sb.Append("],");
                sb.Append($"\"selected_scenery\":\"{EscapeJson(sm.getSelectedScenery() ?? "")}\",");
                sb.Append($"\"selected_track\":\"{EscapeJson(sm.getSelectedTrack() ?? "")}\",");
                sb.Append($"\"selected_quad\":\"{EscapeJson(mm.getSelectedModelName() ?? "")}\"");
                sb.Append("}");

                var dir = Path.GetDirectoryName(_listExportPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_listExportPath, sb.ToString(), new UTF8Encoding(false));
                _catalogExported = true;
                Log.LogInfo($"Exported catalog ({quadItems.Count} quads, {trackItems.Count} tracks) -> {_listExportPath}");
            }
            catch (Exception ex)
            {
                if (now >= _nextCatalogLogTime)
                {
                    _nextCatalogLogTime = now + 2.0f;
                    Log.LogWarning($"Catalog export deferred: {ex}");
                }
            }
        }

        private static int ExtractTrackId(SceneriesManager sm, object trackObj, string expectedName)
        {
            if (trackObj == null) return -1;
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            // First Int32 field of the track DTO populated by SceneriesManager.getAllTracksList() is SQLite `id`.
            foreach (var f in trackObj.GetType().GetFields(flags))
            {
                if (f.FieldType == typeof(int))
                {
                    int id = (int)f.GetValue(trackObj);
                    if (id > 0) return id;
                }
            }
            int fallback = sm.getTrackIDFromName(expectedName);
            return fallback > 0 ? fallback : -1;
        }

        private static string ExtractTrackName(object trackObj)
        {
            if (trackObj is string s) return s;
            var t = trackObj.GetType();
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            foreach (var name in new[] { "name", "trackName", "Title", "title" })
            {
                var f = t.GetField(name, flags);
                if (f != null && f.FieldType == typeof(string))
                    return f.GetValue(trackObj) as string;
                var p = t.GetProperty(name, flags);
                if (p != null && p.PropertyType == typeof(string))
                    return p.GetValue(trackObj) as string;
            }
            // Fallback: first non-empty string field.
            foreach (var f in t.GetFields(flags))
            {
                if (f.FieldType == typeof(string))
                {
                    var val = f.GetValue(trackObj) as string;
                    if (!string.IsNullOrEmpty(val)) return val;
                }
            }
            return trackObj.ToString();
        }

        private bool TryAutoLaunch(float now)
        {
            var sm = GetSceneriesManager();
            var mm = GetModelsManager();
            if (sm == null || mm == null)
            {
                if (now >= _nextLaunchLogTime)
                {
                    _nextLaunchLogTime = now + 2.5f;
                    Log.LogInfo($"Auto-launch waiting (scene={_activeSceneName}, sm={sm != null}, mm={mm != null})");
                }
                return false;
            }

            // Already in a flight scene?
            if (_droneCtrl != null)
            {
                Log.LogInfo("Already in flight scene; skipping auto-launch.");
                return true;
            }

            // Wait until Authorize & bootstrap finish, MainMenu is loaded, and track list is populated.
            var menu = bootstrap.btstrp?.getMenuSystem() ?? UnityEngine.Object.FindObjectOfType<MenuSystem>();
            var allTracksCheck = sm.getAllTracksList();
            if (_activeSceneName != "MainMenu" || menu == null || allTracksCheck == null || allTracksCheck.Count == 0 || (now - _sceneLoadedAt) < 0.8f)
            {
                if (now >= _nextLaunchLogTime)
                {
                    _nextLaunchLogTime = now + 2.5f;
                    Log.LogInfo(
                        $"Auto-launch waiting (scene='{_activeSceneName}', menu={menu != null}, " +
                        $"tracks={allTracksCheck?.Count ?? -1})");
                }
                return false;
            }

            try
            {
                // 1. Optional quad selection.
                if (!string.IsNullOrEmpty(_quadQuery))
                {
                    int quadId = ResolveQuadId(mm, _quadQuery);
                    if (quadId >= 0)
                    {
                        mm.setCurrentModelID(quadId);
                        Log.LogInfo($"Selected quad: id={quadId} name='{mm.getModelNameFromID(quadId)}'");
                    }
                    else
                    {
                        Log.LogWarning($"Quad '{_quadQuery}' not found; using VelociDrone's current quad.");
                    }
                }

                // 2. Resolve track and scenery (both display title and Unity scene name!).
                int trackId = -1;
                string trackName = null;
                string sceneryTitle = _sceneryQuery;
                string scenerySceneName = null;

                if (!string.IsNullOrEmpty(_trackQuery))
                {
                    ResolveTrack(sm, _trackQuery, out trackId, out trackName, out var inferredTitle, out var inferredSceneName);
                    if (trackId >= 0)
                    {
                        if (string.IsNullOrEmpty(sceneryTitle)) sceneryTitle = inferredTitle;
                        if (string.IsNullOrEmpty(_sceneryQuery)) scenerySceneName = inferredSceneName;
                        Log.LogInfo($"Resolved track: id={trackId} name='{trackName}' sceneryTitle='{sceneryTitle}' sceneName='{scenerySceneName}'");
                    }
                    else
                    {
                        Log.LogWarning($"Track '{_trackQuery}' not found in SceneriesManager; launching current selection.");
                    }
                }

                if (string.IsNullOrEmpty(scenerySceneName) && !string.IsNullOrEmpty(sceneryTitle))
                {
                    var mapped = sm.getSceneNameFromTitle(sceneryTitle);
                    scenerySceneName = !string.IsNullOrEmpty(mapped) ? mapped : sceneryTitle;
                }

                var ui = bootstrap.btstrp?.getUIManager();
                if (ui == null)
                {
                    Log.LogWarning("UIManager not ready yet; deferring auto-launch.");
                    return false;
                }

                // 3. Enter SinglePlayer game mode (matching clicking Fly on MainMenu).
                ui.OnFlyClick();

                // 4. Apply Unity scene name & track ID selection.
                if (!string.IsNullOrEmpty(scenerySceneName))
                {
                    sm.setSelectedScenery(scenerySceneName);
                    Log.LogInfo($"Selected scenery sceneName='{scenerySceneName}' (getSelectedScenery='{sm.getSelectedScenery()}')");
                }
                if (trackId >= 0)
                {
                    sm.setSelectedTrack(trackId);
                    Log.LogInfo($"Selected track ID: {trackId}");
                }

                // 5. Trigger VelociDrone's OfflineMode + PhotonNetworkManager scene load!
                Log.LogInfo($"Auto-launching VelociDrone flight via UIManager.onSelectSceneryClick() (offline={PhotonNetwork.OfflineMode}, state={PhotonNetwork.NetworkClientState})...");
                ui.onSelectSceneryClick();
                return true;
            }
            catch (Exception ex)
            {
                if (now >= _nextLaunchLogTime)
                {
                    _nextLaunchLogTime = now + 2.5f;
                    Log.LogWarning($"Auto-launch deferred: {ex.Message}");
                }
                return false;
            }
        }

        private static int ResolveQuadId(ModelsManager mm, string query)
        {
            int exactId = mm.getModelIDFromName(query);
            if (exactId >= 0) return exactId;
            var list = mm.getModelList();
            if (list == null) return -1;
            int subMatch = -1;
            for (int i = 0; i < list.Count; i++)
            {
                var name = mm.getModelNameFromID(i);
                if (string.IsNullOrEmpty(name)) continue;
                if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase)) return i;
                if (subMatch < 0 && name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) subMatch = i;
            }
            return subMatch;
        }

        private static void ResolveTrack(SceneriesManager sm, string query, out int trackId, out string trackName, out string sceneryTitle, out string scenerySceneName)
        {
            trackId = -1;
            trackName = null;
            sceneryTitle = null;
            scenerySceneName = null;

            var all = sm.getAllTracksList();
            if (all == null || all.Count == 0) all = sm.getTrackListUnprotectedAll();
            if (all == null || all.Count == 0) all = sm.getTrackList();
            if (all == null) return;

            object exactObj = null;
            string exactName = null;
            object subObj = null;
            string subName = null;
            var qTrim = query.Trim();
            foreach (var obj in all)
            {
                if (obj == null) continue;
                var name = ExtractTrackName(obj);
                if (string.IsNullOrEmpty(name)) continue;
                if (string.Equals(name.Trim(), qTrim, StringComparison.OrdinalIgnoreCase))
                {
                    exactObj = obj;
                    exactName = name;
                    break;
                }
                if (subObj == null && name.IndexOf(qTrim, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    subObj = obj;
                    subName = name;
                }
            }

            var chosenObj = exactObj ?? subObj;
            var chosenName = exactName ?? subName;
            if (chosenObj != null && chosenName != null)
            {
                trackId = ExtractTrackId(sm, chosenObj, chosenName);
                trackName = chosenName;
                if (trackId > 0)
                {
                    int sid = sm.getSceneIdFromTrackId(trackId);
                    if (sid >= 0)
                    {
                        sceneryTitle = sm.getSceneryTitleFromId(sid);
                        scenerySceneName = sm.getSceneNameFromId(sid);
                    }
                }
            }
        }

        private void TryStartRace()
        {
            try
            {
                if (_requestedLaps > 0 && _raceMgr != null)
                {
                    _raceMgr.setRaceLength(_requestedLaps);
                    _totalLaps = _requestedLaps;
                    Log.LogInfo($"Set VelociDrone race length to {_requestedLaps} lap(s).");
                }
                if (_startRace != null)
                {
                    Log.LogInfo("Triggering StartRace.startNewRace(false)...");
                    _startRace.startNewRace(false);
                }
                else if (_raceMgr != null)
                {
                    Log.LogInfo("Triggering RaceManager.startRace()...");
                    _raceMgr.startRace();
                }
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Auto-start race failed: {ex.Message}");
            }
        }

        // ==================== Live 3D Gate Extraction & Race Status ====================

        private void CollectOrderedGates()
        {
            _orderedGates.Clear();
            var cps = new List<CheckPoint>();
            if (CheckPoint.CheckPointList != null && CheckPoint.CheckPointList.Length > 0)
            {
                foreach (var go in CheckPoint.CheckPointList)
                {
                    if (go == null) continue;
                    var cp = go.GetComponent<CheckPoint>() ?? go.GetComponentInChildren<CheckPoint>();
                    if (cp != null) cps.Add(cp);
                }
            }
            if (cps.Count == 0)
            {
                cps.AddRange(UnityEngine.Object.FindObjectsOfType<CheckPoint>());
            }
            _orderedGates.AddRange(
                cps.Where(c => c != null && c.CheckPointNumber >= 0)
                   .GroupBy(c => c.CheckPointNumber)
                   .OrderBy(g => g.Key)
                   .Select(g => g.First()));
            if (_orderedGates.Count > 0)
                Log.LogInfo($"Collected {_orderedGates.Count} ordered CheckPoints from VelociDrone scene.");
        }

        private static void ExtractGateGeometry(CheckPoint cp, out Vector3 centerUnity, out Vector3 rightUnity, out Vector3 normalUnity, out Vector3 upUnity, out float width, out float height)
        {
            var t = cp.transform;
            var allBoxes = cp.GetComponentsInChildren<BoxCollider>(true);
            var triggerBoxes = allBoxes.Where(b => b != null && b.isTrigger).ToArray();
            var candidateBoxes = triggerBoxes.Length > 0 ? triggerBoxes : allBoxes;

            // Pick the largest trigger BoxCollider if present.
            BoxCollider box = null;
            float bestArea = -1f;
            foreach (var b in candidateBoxes)
            {
                if (b == null) continue;
                var ws = Vector3.Scale(b.size, b.transform.lossyScale);
                float area = Mathf.Abs(ws.x) * Mathf.Abs(ws.y);
                if (area > bestArea)
                {
                    bestArea = area;
                    box = b;
                }
            }

            // VelociDrone gates commonly use a trigger MeshCollider directly on TriggerGate (CheckPoint).
            // The trigger mesh spans out to the inner inflatable tubes/arch curve, so scale to a safe
            // rectangular inner aperture (0.72x) to guarantee clearance on arched & curved gates.
            Collider trigCol = cp.GetComponents<Collider>().FirstOrDefault(c => c != null && c.isTrigger);
            if (trigCol is MeshCollider mc && mc.sharedMesh != null)
            {
                var lb = mc.sharedMesh.bounds;
                centerUnity = t.TransformPoint(lb.center);
                Vector3 s = Vector3.Scale(lb.size, t.lossyScale);
                width = Mathf.Max(1.8f, Mathf.Abs(s.x) * 0.72f);
                height = Mathf.Max(1.8f, Mathf.Abs(s.y) * 0.72f);
                rightUnity = t.right.normalized;
                upUnity = t.up.normalized;
                normalUnity = t.forward.normalized;
            }
            else if (box != null && bestArea >= 0.5f)
            {
                var bt = box.transform;
                centerUnity = bt.TransformPoint(box.center);
                Vector3 s = Vector3.Scale(box.size, bt.lossyScale);
                width = Mathf.Abs(s.x);
                height = Mathf.Abs(s.y);
                rightUnity = bt.right.normalized;
                upUnity = bt.up.normalized;
                normalUnity = bt.forward.normalized;
                if (width < 0.8f) width = 2.7f;
                if (height < 0.8f) height = 2.7f;
            }
            else if (trigCol != null && trigCol.bounds.size.sqrMagnitude > 0.25f)
            {
                centerUnity = trigCol.bounds.center;
                rightUnity = t.right.normalized;
                upUnity = t.up.normalized;
                normalUnity = t.forward.normalized;
                var ext = trigCol.bounds.extents;
                width = 2f * (Mathf.Abs(rightUnity.x) * ext.x + Mathf.Abs(rightUnity.y) * ext.y + Mathf.Abs(rightUnity.z) * ext.z);
                height = 2f * (Mathf.Abs(upUnity.x) * ext.x + Mathf.Abs(upUnity.y) * ext.y + Mathf.Abs(upUnity.z) * ext.z);
                if (width < 0.8f) width = 2.7f;
                if (height < 0.8f) height = 2.7f;
            }
            else
            {
                centerUnity = cp.gatePos != Vector3.zero ? cp.gatePos : t.position;
                rightUnity = t.right.normalized;
                upUnity = t.up.normalized;
                normalUnity = t.forward.normalized;
                width = 2.7f;
                height = 2.7f;
            }
        }

        private static string VecNedJson(Vector3 u)
        {
            // Unity (x right, y up, z forward) -> NED (north=z, east=x, down=-y).
            return string.Format(CultureInfo.InvariantCulture, "[{0:F6},{1:F6},{2:F6}]", u.z, u.x, -u.y);
        }

        private void ExportGatesJson()
        {
            if (_orderedGates.Count == 0 || _droneCtrl == null) return;
            var rb = _droneCtrl.GetComponent<Rigidbody>();
            if (rb == null) return;
            try
            {
                Vector3 spawnU = rb.position;
                var sm = GetSceneriesManager();
                string trackName = sm != null ? (sm.getSelectedTrack() ?? "VelociDrone Track") : "VelociDrone Track";
                string sceneryName = sm != null ? (sm.getSelectedScenery() ?? _activeSceneName) : _activeSceneName;
                int reqLaps = _requestedLaps > 0 ? _requestedLaps : Math.Max(1, CheckPoint.NumberOfLaps);
                bool isCircuit = _orderedGates.Any(g => g.StartFinishCheckPoint);

                var gateEntries = new List<string>();
                for (int i = 0; i < _orderedGates.Count; i++)
                {
                    var cp = _orderedGates[i];
                    ExtractGateGeometry(cp, out var ctr, out var rU, out var nU, out var upU, out var w, out var h);
                    // NED axes: right, normal, down (= -up)
                    var dU = -upU;
                    string ptype = cp.StartFinishCheckPoint ? "StartFinish"
                        : (cp.StartCheckPoint ? "Start" : (cp.FinishCheckPoint ? "Finish" : "Pass"));
                    gateEntries.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{{\"id\":{0},\"checkpoint_number\":{1},\"instance_id\":\"cp_{1}\",\"item_id\":\"{2}\"," +
                        "\"position\":{3},\"opening_center\":{3}," +
                        "\"axes_ned\":[{4},{5},{6}]," +
                        "\"width\":{7:F4},\"height\":{8:F4},\"opening_offset_up\":0.0,\"passage_type\":\"{9}\"}}",
                        i,
                        cp.CheckPointNumber,
                        cp.isFlag() ? "VelociDroneFlag" : "VelociDroneGate",
                        VecNedJson(ctr),
                        VecNedJson(rU),
                        VecNedJson(nU),
                        VecNedJson(dU),
                        w,
                        h,
                        ptype));
                }

                string bfJson = "";
                try { bfJson = _droneCtrl.bf?.getJsonStr() ?? ""; } catch { }

                string json = string.Format(
                    CultureInfo.InvariantCulture,
                    "{{\"name\":\"{0}\",\"environment\":\"{1}\",\"required_laps\":{2},\"is_circuit\":{3}," +
                    "\"spawn\":{4},\"betaflight_json\":\"{5}\",\"gates\":[{6}]}}",
                    EscapeJson(trackName),
                    EscapeJson(sceneryName),
                    reqLaps,
                    isCircuit ? "true" : "false",
                    VecNedJson(spawnU),
                    EscapeJson(bfJson),
                    string.Join(",", gateEntries));

                var dir = Path.GetDirectoryName(_gatesExportPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_gatesExportPath, json, new UTF8Encoding(false));
                _gatesExported = true;
                Log.LogInfo($"Exported {_orderedGates.Count} live NED gates + spawn to {_gatesExportPath}");
            }
            catch (Exception ex)
            {
                Log.LogError($"Failed to export gates JSON: {ex}");
            }
        }

        private void PublishGateCentersIfReady()
        {
            if (_gateCentersPublished || _statusWriter == null || _orderedGates.Count == 0) return;
            var centers = new List<string>();
            foreach (var cp in _orderedGates)
            {
                ExtractGateGeometry(cp, out var ctr, out _, out _, out _, out _, out _);
                centers.Add(VecNedJson(ctr));
            }
            _statusWriter.WriteLine("{\"gate_centers\":[" + string.Join(",", centers) + "]}");
            _gateCentersPublished = true;
            Log.LogInfo($"Published {centers.Count} live gate_centers to race-status.jsonl.");
        }

        private void ObserveAndWriteRaceStatus()
        {
            if (_statusWriter == null || _droneCtrl == null) return;
            if (_orderedGates.Count == 0) CollectOrderedGates();
            PublishGateCentersIfReady();

            if (CheckPoint.RaceStarted && !_raceStarted)
            {
                _raceStarted = true;
                _raceStartTime = Time.time;
            }
            if (CheckPoint.NumberOfLaps > 0)
                _totalLaps = CheckPoint.NumberOfLaps;
            if (CheckPoint.laps > 0)
                _currentLap = Math.Max(_currentLap, CheckPoint.laps);

            float elapsed = _raceStarted
                ? (_raceCompleted ? _raceFinishTime : (Time.time - _raceStartTime))
                : 0f;

            var line = string.Format(
                CultureInfo.InvariantCulture,
                "{{\"started\":{0},\"valid\":{1},\"completed\":{2},\"time_seconds\":{3:F6}," +
                "\"active_gate_index\":{4},\"lap\":{5},\"total_laps\":{6},\"finish_time_seconds\":{7:F6}," +
                "\"armed\":{8},\"collisions\":{9}}}",
                _raceStarted ? "true" : "false",
                _raceValid ? "true" : "false",
                _raceCompleted ? "true" : "false",
                elapsed,
                _activeGateIndex,
                _currentLap,
                _totalLaps,
                _raceFinishTime,
                _droneArmed ? "true" : "false",
                _collisionCount);
            _statusWriter.WriteLine(line);
        }

        // ==================== Race Event Notifications ====================

        internal void NotifyRaceStarted()
        {
            _raceStarted = true;
            _raceCompleted = false;
            _raceValid = true;
            _raceStartTime = Time.time;
            _raceFinishTime = 0f;
            _activeGateIndex = 0;
            _currentLap = 1;
            _collisionCount = 0;
            if (_requestedLaps > 0)
            {
                CheckPoint.NumberOfLaps = _requestedLaps;
                try { _raceMgr?.setNewLapCount(_requestedLaps); } catch { }
                try { _raceMgr?.setRaceLength(_requestedLaps); } catch { }
                _totalLaps = _requestedLaps;
            }
            var rb = _droneCtrl?.GetComponent<Rigidbody>();
            var p = rb != null ? rb.position : Vector3.zero;
            Log.LogInfo($"Race GO! t={_raceStartTime:F3} totalLaps={_totalLaps} spawn_ned=({p.z:F2},{p.x:F2},{-p.y:F2})");
            if (!_gatesExported && !string.IsNullOrEmpty(_gatesExportPath) && _droneCtrl != null)
            {
                if (_orderedGates.Count == 0) CollectOrderedGates();
                ExportGatesJson();
            }
        }

        internal void NotifyGatePassed(CheckPoint cp)
        {
            if (cp == null) return;
            if (!_raceStarted) NotifyRaceStarted();
            _activeGateIndex++;
            Log.LogInfo($"Gate passed: #{cp.CheckPointNumber} -> active_gate_index={_activeGateIndex} lap={_currentLap}/{_totalLaps}");
        }

        internal void NotifyLapChanged(int lap)
        {
            if (lap > 0) _currentLap = lap;
            Log.LogInfo($"Lap update: {_currentLap}/{_totalLaps}");
        }

        internal void NotifyRaceFinished()
        {
            if (!_raceStarted || _raceCompleted) return;
            _raceCompleted = true;
            _raceFinishTime = Time.time - _raceStartTime;
            Log.LogInfo($"Race finished! finish_time={_raceFinishTime:F3}s collisions={_collisionCount}");
            ObserveAndWriteRaceStatus();
        }

        internal void NotifyCrash()
        {
            if (!_raceStarted || _raceCompleted) return;
            _collisionCount++;
            Log.LogInfo($"Crash #{_collisionCount}");
        }

        // ==================== UDP Control Server ====================

        private void StartControlServer(int port)
        {
            _ctrlUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
            _ctrlUdp.Client.ReceiveTimeout = 200;
            _running = true;
            _ctrlThread = new Thread(ControlLoop) { IsBackground = true, Name = "VelocidroneBridgeCtrl" };
            _ctrlThread.Start();
            Log.LogInfo($"UDP command bridge listening on 127.0.0.1:{port}");
        }

        private void ControlLoop()
        {
            var remote = new IPEndPoint(IPAddress.Any, 0);
            while (_running)
            {
                byte[] data;
                try { data = _ctrlUdp.Receive(ref remote); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                catch { continue; }

                if (data == null || data.Length < CtrlPacketSize || data[0] != CtrlMagic)
                    continue;

                byte cmd = data[3];
                float roll = BitConverter.ToSingle(data, 4);
                float pitch = BitConverter.ToSingle(data, 8);
                float yaw = BitConverter.ToSingle(data, 12);
                float throttle = BitConverter.ToSingle(data, 16);
                byte flags = data[20];
                bool armed = (flags & FlagArmed) != 0;

                if (cmd == CmdPing)
                {
                    try { _ctrlUdp.Send(new byte[] { CtrlMagic, 0x01 }, 2, remote); } catch { }
                    continue;
                }

                if (cmd == CmdReset)
                {
                    lock (InputLock)
                    {
                        InjectedRoll = 0f;
                        InjectedPitch = 0f;
                        InjectedYaw = 0f;
                        InjectedThrottle = -1f;
                        InjectedArmed = false;
                        LastCommandTicks = Stopwatch.GetTimestamp();
                    }
                    _mainQueue.Enqueue(() =>
                    {
                        if (_droneCtrl != null)
                        {
                            Log.LogInfo("Executing remote VDroneCtrl.manualReset().");
                            _droneCtrl.manualReset();
                        }
                    });
                    try { _ctrlUdp.Send(new byte[] { CtrlMagic, 0x01 }, 2, remote); } catch { }
                    continue;
                }

                lock (InputLock)
                {
                    if (cmd == CmdSticks)
                    {
                        InjectedRoll = Mathf.Clamp(roll, -1f, 1f);
                        InjectedPitch = Mathf.Clamp(pitch, -1f, 1f);
                        InjectedYaw = Mathf.Clamp(yaw, -1f, 1f);
                        InjectedThrottle = Mathf.Clamp(throttle, -1f, 1f);
                        InjectedArmed = armed;
                    }
                    else if (cmd == CmdArm)
                    {
                        InjectedRoll = 0f;
                        InjectedPitch = 0f;
                        InjectedYaw = 0f;
                        InjectedThrottle = -1f;
                        InjectedArmed = true;
                        _mainQueue.Enqueue(() =>
                        {
                            if (_droneCtrl != null && _droneCtrl.bf != null)
                            {
                                var f = typeof(BetaFlight420).GetField("armed", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                f?.SetValue(_droneCtrl.bf, true);
                            }
                        });
                    }
                    else if (cmd == CmdDisarm)
                    {
                        InjectedRoll = 0f;
                        InjectedPitch = 0f;
                        InjectedYaw = 0f;
                        InjectedThrottle = -1f;
                        InjectedArmed = false;
                        _mainQueue.Enqueue(() =>
                        {
                            _droneCtrl?.quickBFDisarm();
                        });
                    }
                    LastCommandTicks = Stopwatch.GetTimestamp();
                }
            }
        }

        // ==================== Helpers ====================

        private void TryMuteFmod()
        {
            try
            {
                var rm = Type.GetType("FMODUnity.RuntimeManager, FMODUnity");
                if (rm == null) return;
                var initProp = rm.GetProperty("IsInitialized", BindingFlags.Public | BindingFlags.Static);
                if (initProp != null && !(bool)initProp.GetValue(null)) return;
                var muteMethod = rm.GetMethod("MuteAllEvents", BindingFlags.Public | BindingFlags.Static);
                if (muteMethod != null)
                {
                    muteMethod.Invoke(null, new object[] { true });
                    _fmodMuted = true;
                    Log.LogInfo("Muted FMOD master audio.");
                }
            }
            catch { }
        }

        private static void WriteU16(byte[] buf, int offset, ushort val)
        {
            buf[offset] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
        }

        private static void WriteU32(byte[] buf, int offset, uint val)
        {
            buf[offset] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
            buf[offset + 2] = (byte)((val >> 16) & 0xFF);
            buf[offset + 3] = (byte)((val >> 24) & 0xFF);
        }

        private static void WriteI64(byte[] buf, int offset, long val)
        {
            var b = BitConverter.GetBytes(val);
            Buffer.BlockCopy(b, 0, buf, offset, 8);
        }

        private static void WriteF32(byte[] buf, int offset, float val)
        {
            var b = BitConverter.GetBytes(val);
            Buffer.BlockCopy(b, 0, buf, offset, 4);
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n");
        }
    }

    internal class BridgeRunner : MonoBehaviour
    {
        private void Update() => Plugin.Instance?.Tick();
        private void FixedUpdate() => Plugin.Instance?.PhysicsTick();
        private void LateUpdate() => Plugin.Instance?.LateTick();
    }

    internal static class InputPatches
    {
        internal static void ReceiverUpdatePostfix(Receiver __instance)
        {
            if (!Plugin.InputOverrideActive || __instance == null || __instance.ReceivedBytes == null) return;
            if (__instance.ReceivedBytes.Length < 5) return;
            lock (Plugin.InputLock)
            {
                // Exact channel layout & sign mapping verified against VDroneCtrl.FixedUpdate & BetaFlight420.getRCDataRaw:
                //   [1]=Throttle (-1..+1), [2]=-Roll, [3]=Pitch (+down Mode 2), [4]=-Yaw
                __instance.ReceivedBytes[1] = Plugin.InjectedThrottle;
                __instance.ReceivedBytes[2] = -Plugin.InjectedRoll;
                __instance.ReceivedBytes[3] = Plugin.InjectedPitch;
                __instance.ReceivedBytes[4] = -Plugin.InjectedYaw;
            }
        }

        internal static void RewiredGetAxisPostfix(string actionName, ref float __result)
        {
            if (!Plugin.InputOverrideActive || string.IsNullOrEmpty(actionName)) return;
            lock (Plugin.InputLock)
            {
                if (string.Equals(actionName, "Throttle", StringComparison.OrdinalIgnoreCase)) __result = Plugin.InjectedThrottle;
                else if (string.Equals(actionName, "Roll", StringComparison.OrdinalIgnoreCase)) __result = -Plugin.InjectedRoll;
                else if (string.Equals(actionName, "Pitch", StringComparison.OrdinalIgnoreCase)) __result = Plugin.InjectedPitch;
                else if (string.Equals(actionName, "Yaw", StringComparison.OrdinalIgnoreCase)) __result = -Plugin.InjectedYaw;
            }
        }
    }

    internal static class RacePatches
    {
        internal static void RaceStartPostfix() => Plugin.Instance?.NotifyRaceStarted();
        internal static void RaceFinishPostfix() => Plugin.Instance?.NotifyRaceFinished();
        internal static void SetLastPassedGatePostfix(CheckPoint __0) => Plugin.Instance?.NotifyGatePassed(__0);
        internal static void UpdateLapPostfix(int __0) => Plugin.Instance?.NotifyLapChanged(__0);
        internal static void CrashPostfix() => Plugin.Instance?.NotifyCrash();
    }
}
