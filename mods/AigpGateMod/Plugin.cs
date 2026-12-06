using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace AigpGateMod
{
    /// <summary>
    /// VelociDrone BepInEx 5 mod: registers the official AI Grand Prix (AIGP)
    /// VADR-TS-002 gate (2700x2700mm outer frame, 1500x1500mm inner opening,
    /// 140mm depth) as a dedicated Track Editor item ("DefaultAigpGate", ID 9001)
    /// without altering any stock VelociDrone gates or stock tracks.
    ///
    /// Press F8 in flight to spawn a standalone visual preview in front of the camera.
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.nicholasleland.velocidrone.aigpgatemod";
        public const string Name = "VelociDrone AIGP Gate Mod";
        public const string Version = "0.1.0";

        public const int AigpPrefabId = 9001;
        public const string AigpPrefabName = "DefaultAigpGate";
        public const string AigpPrefabType = "Gates";
        public const string AigpImageKey = "aigp_gate";

        public const float OuterMeters = 2.7f;
        public const float InnerOpeningMeters = 1.5f;
        public const float FrameDepthMeters = 0.14f;
        public const float TriggerDepthMeters = 0.6f;
        public const float LiftMeters = OuterMeters / 2f; // 1.35m so bottom rests on y=0

        internal static ManualLogSource Log;
        internal static GameObject GateVisualPrefab;
        internal static Sprite IconSprite;
        internal static GameObject RuntimeGateTemplate;

        private static readonly Dictionary<string, Mesh> MeshCache = new Dictionary<string, Mesh>();
        private static bool _loadingTemplate;

        private void Awake()
        {
            Log = Logger;

            string pluginDir = Path.GetDirectoryName(Info.Location) ?? ".";
            string bundlePath = Path.Combine(pluginDir, "aigpgate");
            if (!File.Exists(bundlePath))
            {
                Log.LogError($"AssetBundle not found at {bundlePath}. AigpGateMod will not load.");
                return;
            }

            AssetBundle bundle = AssetBundle.LoadFromFile(bundlePath);
            if (bundle == null)
            {
                Log.LogError($"Failed to load AssetBundle from {bundlePath}.");
                return;
            }

            GateVisualPrefab = bundle.LoadAsset<GameObject>("AigpGate");
            if (GateVisualPrefab == null)
            {
                Log.LogError("AssetBundle loaded, but 'AigpGate' prefab was not found inside it.");
                return;
            }
            DontDestroyOnLoad(GateVisualPrefab);
            FixShadersIfNeeded(GateVisualPrefab);

            IconSprite = bundle.LoadAsset<Sprite>("aigp_gate_icon");
            if (IconSprite == null)
            {
                var subs = bundle.LoadAssetWithSubAssets<Sprite>("aigp_gate_icon");
                if (subs != null && subs.Length > 0) IconSprite = subs[0];
            }

            var harmony = new Harmony(Guid);
            ApplyPatches(harmony);
            Log.LogInfo($"AIGP gate loaded (prefabId={AigpPrefabId}, name='{AigpPrefabName}', icon={IconSprite != null}).");
        }

        private void Update()
        {
            if (GateVisualPrefab == null || !Input.GetKeyDown(KeyCode.F8)) return;
            Camera cam = Camera.main ?? FindObjectsOfType<Camera>().FirstOrDefault(c => c.isActiveAndEnabled);
            if (cam == null) return;
            Vector3 pos = cam.transform.position + cam.transform.forward * 4f;
            Quaternion rot = Quaternion.LookRotation(-cam.transform.forward, Vector3.up);
            var go = Instantiate(GateVisualPrefab, pos, rot);
            go.name = "AigpGate (preview)";
            Log.LogInfo($"Spawned AIGP gate preview at {pos}");
        }

        private static void ApplyPatches(Harmony harmony)
        {
            var bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

            // 1. Catalog injection into DatabaseManager (Track Editor + RaceManager prefab lookup).
            Patch(harmony, typeof(DatabaseManager).GetMethod("GetTrackPrefabs", bf),
                postfix: typeof(CatalogPatches).GetMethod(nameof(CatalogPatches.GetTrackPrefabsPostfix), bf));
            Patch(harmony, typeof(DatabaseManager).GetMethod("GetTrackPrefabSlots", bf),
                postfix: typeof(CatalogPatches).GetMethod(nameof(CatalogPatches.GetTrackPrefabSlotsPostfix), bf));
            Patch(harmony, typeof(DatabaseManager).GetMethod("GetPrefabNameByID", bf),
                prefix: typeof(CatalogPatches).GetMethod(nameof(CatalogPatches.GetPrefabNameByIdPrefix), bf));
            Patch(harmony, typeof(DatabaseManager).GetMethod("GetPrefabTypeByID", bf),
                prefix: typeof(CatalogPatches).GetMethod(nameof(CatalogPatches.GetPrefabTypeByIdPrefix), bf));

            // 2. Runtime prefab instantiation for RaceManager & RTEditorMgr (only touches DefaultAigpGate!).
            Patch(harmony, typeof(RaceManager).GetMethod("loadAssetFromBundle", bf),
                prefix: typeof(PrefabPatches).GetMethod(nameof(PrefabPatches.RaceLoadAssetPrefix), bf));
            Patch(harmony, typeof(RTEditorMgr).GetMethod("loadAssetFromBundle", bf),
                prefix: typeof(PrefabPatches).GetMethod(nameof(PrefabPatches.EditorLoadAssetPrefix), bf));

            // 3. Track Editor palette icon override for "aigp_gate".
            Patch(harmony, typeof(Resources).GetMethod("Load", new[] { typeof(string), typeof(Type) }),
                prefix: typeof(IconPatches).GetMethod(nameof(IconPatches.ResourcesLoadPrefix), bf));
        }

        private static void Patch(Harmony harmony, MethodInfo target, MethodInfo prefix = null, MethodInfo postfix = null)
        {
            if (target == null)
            {
                Log.LogWarning($"Patch target not found (prefix={prefix?.Name}, postfix={postfix?.Name})");
                return;
            }
            harmony.Patch(
                target,
                prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(postfix) : null);
        }

        internal static bool IsAigpName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string clean = name.TrimStart('_');
            return string.Equals(clean, AigpPrefabName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Lazily constructs a reusable VelociDrone gate template cloned from stock
        /// DefaultCanvasGate (preserving CheckPoint, TriggerGate, indicators, audio,
        /// and Track Editor compatibility), with visuals, solid frame collider, and
        /// trigger box converted to the exact 2.7m / 1.5m AIGP specification.
        /// </summary>
        internal static GameObject GetOrCreateRuntimeTemplate(Func<string, string, GameObject> stockLoader)
        {
            if (RuntimeGateTemplate != null) return RuntimeGateTemplate;
            if (_loadingTemplate || GateVisualPrefab == null) return null;

            _loadingTemplate = true;
            try
            {
                GameObject stockBase = stockLoader("DefaultCanvasGate", "gates")
                    ?? stockLoader("DefaultAlignGateRed", "gates");
                if (stockBase == null)
                {
                    Log.LogError("Could not load stock VelociDrone base gate prefab ('DefaultCanvasGate').");
                    return null;
                }

                // Clone into an inactive hidden template so Unity Instantiate() returns a clean active gate.
                bool prevActive = stockBase.activeSelf;
                GameObject template = Instantiate(stockBase);
                template.SetActive(false);
                template.name = AigpPrefabName;
                DontDestroyOnLoad(template);

                // Normalize root scale so all child math is in exact meters.
                template.transform.position = Vector3.zero;
                template.transform.rotation = Quaternion.identity;
                template.transform.localScale = Vector3.one;

                // 1. Capture VelociDrone's own native gate shader before hiding stock visual meshes.
                Shader nativeGateShader = null;
                foreach (var r in template.GetComponentsInChildren<Renderer>(true))
                {
                    if (r == null) continue;
                    if (string.Equals(r.gameObject.name, "Indicator", StringComparison.OrdinalIgnoreCase))
                    {
                        r.transform.localPosition = new Vector3(0f, LiftMeters, 0f);
                        continue;
                    }
                    if (nativeGateShader == null && r.sharedMaterial != null && r.sharedMaterial.shader != null)
                    {
                        var sh = r.sharedMaterial.shader;
                        if (sh.isSupported && sh.name != "Hidden/InternalErrorShader")
                            nativeGateShader = sh;
                    }
                    r.enabled = false;
                }

                // 2. Attach AIGP visual mesh centered at (0, 1.35m, 0) so bottom rests on y=0.
                //    AigpGate's branded front face is local +Z; VelociDrone's CheckPoint forward pass
                //    direction is +Z (approaching drone views -Z), so rotate 180 deg around Y to face
                //    the branded texture toward the approaching pilot.
                GameObject visual = Instantiate(GateVisualPrefab, template.transform);
                visual.name = "AigpGateVisual";
                visual.transform.localPosition = new Vector3(0f, LiftMeters, 0f);
                visual.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                visual.transform.localScale = Vector3.one;
                FixShadersIfNeeded(visual, nativeGateShader);
                foreach (var c in visual.GetComponentsInChildren<Collider>(true))
                {
                    c.enabled = false;
                    DestroyImmediate(c);
                }

                // 3. Replace solid colliders with exact 4-bar 2.7m / 1.5m / 0.14m AIGP frame collider.
                MeshCollider rootCol = template.GetComponent<MeshCollider>();
                if (rootCol == null) rootCol = template.AddComponent<MeshCollider>();
                rootCol.convex = false;
                rootCol.isTrigger = false;
                rootCol.sharedMesh = GetFrameMesh(Vector3.one);

                foreach (var c in template.GetComponentsInChildren<Collider>(true))
                {
                    if (c == rootCol || c.isTrigger) continue;
                    c.enabled = false;
                }

                // 4. Replace TriggerGate (CheckPoint) trigger collider with exact 1.5m x 1.5m x 0.6m BoxCollider.
                CheckPoint cp = template.GetComponentInChildren<CheckPoint>(true);
                if (cp != null)
                {
                    Transform ct = cp.transform;
                    foreach (var oldTrig in cp.GetComponents<Collider>())
                    {
                        oldTrig.enabled = false;
                        DestroyImmediate(oldTrig);
                    }
                    Vector3 scale = Abs(ct.lossyScale);
                    if (scale.x < 1e-4f) scale.x = 1f;
                    if (scale.y < 1e-4f) scale.y = 1f;
                    if (scale.z < 1e-4f) scale.z = 1f;
                    Vector3 localCenter = ct.InverseTransformPoint(new Vector3(0f, LiftMeters, 0f));
                    Vector3 localSize = new Vector3(
                        InnerOpeningMeters / scale.x,
                        InnerOpeningMeters / scale.y,
                        TriggerDepthMeters / scale.z);

                    BoxCollider box = cp.gameObject.AddComponent<BoxCollider>();
                    box.isTrigger = true;
                    box.center = localCenter;
                    box.size = localSize;
                    cp.gatePos = new Vector3(0f, LiftMeters, 0f);

                    Transform originT = cp.getOriginPosition();
                    Transform resetT = cp.getResetPosition();
                    if (originT != null && resetT != null)
                    {
                        Vector3 dir = resetT.position - originT.position;
                        Log.LogInfo(
                            $"Stock gate dir=(reset-origin)={dir} origin={originT.position} " +
                            $"reset={resetT.position} cpRot={cp.transform.localEulerAngles}");
                        // CheckPoint validates passage via Dot(resetPosition - originPosition, velocity) >= 0.
                        // Align (resetPosition - originPosition) with +Z (template.transform.forward) so
                        // standard track JSON forward yaw matches forward passage through the AIGP gate.
                        if (Vector3.Dot(dir, template.transform.forward) < 0f)
                        {
                            Vector3 tmp = originT.position;
                            originT.position = resetT.position;
                            resetT.position = tmp;
                            Log.LogInfo("Aligned AIGP Gate CheckPoint pass direction (resetPosition - originPosition) -> +Z.");
                        }
                    }
                    // Keep parked template invisible to FindGameObjectsWithTag("checkpoint") and CheckPoint.Start(),
                    // while AigpGateCloneActivator synchronously restores tag & CheckPoint on every instantiated gate!
                    cp.gameObject.AddComponent<AigpGateCloneActivator>();
                    cp.gameObject.tag = "Untagged";
                    cp.enabled = false;
                    cp.CheckPointNumber = -999;
                }

                template.transform.position = new Vector3(0f, -10000f, 0f);
                template.SetActive(prevActive);

                RuntimeGateTemplate = template;
                Log.LogInfo("Created cached VelociDrone AIGP Gate runtime template (2.7m frame, 1.5m opening).");
                return RuntimeGateTemplate;
            }
            catch (Exception ex)
            {
                Log.LogError($"Failed to build AIGP Gate template: {ex}");
                return null;
            }
            finally
            {
                _loadingTemplate = false;
            }
        }

        private static void FixShadersIfNeeded(GameObject go, Shader preferredShader = null)
        {
            // Always rebind AssetBundle materials to VelociDrone's own compiled runtime shader:
            // precompiled shaders inside a bundle built for another Unity version often pass
            // isSupported==true yet render solid black or drop _MainTex in VelociDrone.
            Shader target = preferredShader
                ?? Shader.Find("Standard")
                ?? Shader.Find("Legacy Shaders/Diffuse")
                ?? Shader.Find("Mobile/Diffuse");
            if (target == null)
            {
                Log?.LogWarning("No runtime replacement shader found for AIGP Gate materials.");
                return;
            }
            Log?.LogInfo($"Rebinding AIGP Gate materials to native VelociDrone shader '{target.name}'.");
            foreach (var r in go.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                var mats = r.sharedMaterials;
                if (mats == null) continue;
                bool changed = false;
                for (int i = 0; i < mats.Length; i++)
                {
                    var oldMat = mats[i];
                    if (oldMat == null) continue;

                    Texture tex = oldMat.mainTexture;
                    if (tex == null && oldMat.HasProperty("_BaseMap")) tex = oldMat.GetTexture("_BaseMap");
                    if (tex == null && oldMat.HasProperty("_MainTex")) tex = oldMat.GetTexture("_MainTex");

                    Color col = Color.white;
                    if (oldMat.HasProperty("_Color")) col = oldMat.GetColor("_Color");
                    else if (oldMat.HasProperty("_BaseColor")) col = oldMat.GetColor("_BaseColor");

                    Vector2 scale = oldMat.HasProperty("_MainTex") ? oldMat.GetTextureScale("_MainTex") : Vector2.one;
                    Vector2 offset = oldMat.HasProperty("_MainTex") ? oldMat.GetTextureOffset("_MainTex") : Vector2.zero;
                    Texture bump = oldMat.HasProperty("_BumpMap") ? oldMat.GetTexture("_BumpMap") : null;

                    Log?.LogInfo(
                        $"  Mat[{i}] '{oldMat.name}' oldShader='{oldMat.shader?.name}' " +
                        $"tex='{(tex != null ? $"{tex.name} ({tex.width}x{tex.height})" : "NULL")}' col={col}");

                    var fresh = new Material(target)
                    {
                        name = oldMat.name + "_VD",
                        color = col,
                    };
                    if (tex != null)
                    {
                        fresh.mainTexture = tex;
                        if (fresh.HasProperty("_MainTex"))
                        {
                            fresh.SetTexture("_MainTex", tex);
                            fresh.SetTextureScale("_MainTex", scale);
                            fresh.SetTextureOffset("_MainTex", offset);
                        }
                        if (fresh.HasProperty("_BaseMap"))
                        {
                            fresh.SetTexture("_BaseMap", tex);
                        }
                    }
                    if (bump != null && fresh.HasProperty("_BumpMap"))
                    {
                        fresh.SetTexture("_BumpMap", bump);
                    }
                    if (fresh.HasProperty("_Metallic")) fresh.SetFloat("_Metallic", 0f);
                    if (fresh.HasProperty("_Glossiness")) fresh.SetFloat("_Glossiness", 0.2f);
                    if (fresh.HasProperty("_Smoothness")) fresh.SetFloat("_Smoothness", 0.2f);

                    mats[i] = fresh;
                    changed = true;
                }
                if (changed)
                {
                    r.sharedMaterials = mats;
                }
            }
        }

        internal static Mesh GetFrameMesh(Vector3 scale)
        {
            string key = $"frame:{scale.x:F4},{scale.y:F4},{scale.z:F4}";
            if (MeshCache.TryGetValue(key, out var cached) && cached != null) return cached;

            float half = OuterMeters / 2f;
            float innerHalf = InnerOpeningMeters / 2f;
            float mid = (innerHalf + half) / 2f;
            float border = half - innerHalf;
            float y = LiftMeters;

            var boxes = new (Vector3 center, Vector3 size)[]
            {
                (new Vector3(0f, y + mid, 0f), new Vector3(OuterMeters, border, FrameDepthMeters)),
                (new Vector3(0f, y - mid, 0f), new Vector3(OuterMeters, border, FrameDepthMeters)),
                (new Vector3(-mid, y, 0f), new Vector3(border, InnerOpeningMeters, FrameDepthMeters)),
                (new Vector3(mid, y, 0f), new Vector3(border, InnerOpeningMeters, FrameDepthMeters)),
            };

            var verts = new List<Vector3>();
            var tris = new List<int>();
            int[][] faces =
            {
                new[] { 0, 2, 3, 1 }, new[] { 4, 5, 7, 6 },
                new[] { 0, 1, 5, 4 }, new[] { 2, 6, 7, 3 },
                new[] { 0, 4, 6, 2 }, new[] { 1, 3, 7, 5 },
            };

            foreach (var (center, size) in boxes)
            {
                int start = verts.Count;
                for (int i = 0; i < 8; i++)
                {
                    var corner = new Vector3(
                        (i & 1) == 0 ? -0.5f : 0.5f,
                        (i & 2) == 0 ? -0.5f : 0.5f,
                        (i & 4) == 0 ? -0.5f : 0.5f);
                    Vector3 v = center + Vector3.Scale(corner, size);
                    verts.Add(new Vector3(v.x / scale.x, v.y / scale.y, v.z / scale.z));
                }
                foreach (var f in faces)
                {
                    tris.Add(start + f[0]); tris.Add(start + f[1]); tris.Add(start + f[2]);
                    tris.Add(start + f[0]); tris.Add(start + f[2]); tris.Add(start + f[3]);
                }
            }

            var mesh = new Mesh { name = "AigpFrameCollider" };
            mesh.SetVertices(verts);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            MeshCache[key] = mesh;
            return mesh;
        }

        private static Vector3 Abs(Vector3 v) => new Vector3(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
    }

    internal sealed class AigpGateCloneActivator : MonoBehaviour
    {
        private void Awake()
        {
            if (Plugin.RuntimeGateTemplate == null || transform.root.gameObject == Plugin.RuntimeGateTemplate)
                return;
            gameObject.tag = "checkpoint";
            var cp = GetComponent<CheckPoint>();
            if (cp != null) cp.enabled = true;
        }
    }

    internal static class CatalogPatches
    {
        private static hcpihdogfph CreateAigpDto()
        {
            return new hcpihdogfph
            {
                lpjiajppfeo = Plugin.AigpPrefabId,
                gimhbhhbdld = Plugin.AigpPrefabName,
                nhlceaeflcp = Plugin.AigpPrefabType,
                chhocamfbdg = true,
                mgnpdjohoae = Plugin.AigpImageKey,
                kpahnoohnoa = 0,
            };
        }

        private static bool ShouldIncludeInQuery(string sqlSuffix)
        {
            if (string.IsNullOrEmpty(sqlSuffix)) return true;
            // Include when no type filter is present, or when filtering for Gates.
            if (sqlSuffix.IndexOf("type", StringComparison.OrdinalIgnoreCase) < 0) return true;
            return sqlSuffix.IndexOf("Gates", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static void GetTrackPrefabsPostfix(string __0, ref List<hcpihdogfph> __result)
        {
            if (__result == null || !ShouldIncludeInQuery(__0)) return;
            if (__result.Any(x => x != null && x.lpjiajppfeo == Plugin.AigpPrefabId)) return;
            __result.Insert(0, CreateAigpDto());
        }

        internal static void GetTrackPrefabSlotsPostfix(string __0, ref List<hcpihdogfph> __result)
        {
            if (__result == null || !ShouldIncludeInQuery(__0)) return;
            if (__result.Any(x => x != null && x.lpjiajppfeo == Plugin.AigpPrefabId)) return;
            __result.Insert(0, CreateAigpDto());
        }

        internal static bool GetPrefabNameByIdPrefix(int __0, ref string __result)
        {
            if (__0 == Plugin.AigpPrefabId)
            {
                __result = Plugin.AigpPrefabName;
                return false;
            }
            return true;
        }

        internal static bool GetPrefabTypeByIdPrefix(int __0, ref string __result)
        {
            if (__0 == Plugin.AigpPrefabId)
            {
                __result = Plugin.AigpPrefabType;
                return false;
            }
            return true;
        }
    }

    internal static class PrefabPatches
    {
        internal static bool RaceLoadAssetPrefix(RaceManager __instance, string __0, string __1, ref GameObject __result)
        {
            if (!Plugin.IsAigpName(__0)) return true;
            var tpl = Plugin.GetOrCreateRuntimeTemplate((n, t) => __instance.loadAssetFromBundle(n, t));
            if (tpl == null) return true;
            // Re-enable CheckPoint on the template only for Instantiate? Better: enable it on the cloned gate
            // in CheckPoint.Awake or keep template active=true with CheckPoint enabled and hide template cleanly!
            // Actually, RaceManager immediately calls Instantiate(result) -> Awake() runs on the clone!
            var cp = tpl.GetComponentInChildren<CheckPoint>(true);
            if (cp != null) cp.enabled = true;
            __result = tpl;
            return false;
        }

        internal static bool EditorLoadAssetPrefix(RTEditorMgr __instance, string __0, string __1, ref GameObject __result)
        {
            if (!Plugin.IsAigpName(__0)) return true;
            var loadMethod = typeof(RTEditorMgr).GetMethod("loadAssetFromBundle",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (loadMethod == null) return true;
            var tpl = Plugin.GetOrCreateRuntimeTemplate((n, t) => loadMethod.Invoke(__instance, new object[] { n, t }) as GameObject);
            if (tpl == null) return true;
            var cp = tpl.GetComponentInChildren<CheckPoint>(true);
            if (cp != null) cp.enabled = true;
            __result = tpl;
            return false;
        }
    }

    internal static class IconPatches
    {
        internal static bool ResourcesLoadPrefix(string path, Type systemTypeInstance, ref UnityEngine.Object __result)
        {
            if (Plugin.IconSprite == null || string.IsNullOrEmpty(path)) return true;
            if (path.EndsWith(Plugin.AigpImageKey, StringComparison.OrdinalIgnoreCase))
            {
                if (systemTypeInstance == typeof(Sprite))
                {
                    __result = Plugin.IconSprite;
                    return false;
                }
                if (systemTypeInstance == typeof(Texture2D) && Plugin.IconSprite.texture != null)
                {
                    __result = Plugin.IconSprite.texture;
                    return false;
                }
            }
            return true;
        }
    }
}
