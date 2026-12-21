using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ShipwrightAndTransport
{

    internal sealed class PlateItem : MonoBehaviour
    {
        internal static readonly HashSet<PlateItem> Live = new HashSet<PlateItem>();
        internal PlateRecord Record;
        internal string FaceKey;

        private void Start()
        {
            Live.Add(this);
            var saveable = GetComponent<SaveablePrefab>();
            if (Record == null && saveable) Record = Plates.RecordOf(saveable.instanceId);
            if (Record == null)
            {
                Log.Warn("Plates: a name plate (instance " + (saveable ? saveable.instanceId : 0) + ") has no record; it shows no name.");
                return;
            }
            var style = (saveable ? PlateData.StyleOfPrefab(saveable.prefabIndex) : null) ?? PlateData.Style(Record.style);
            var renderer = GetComponent<MeshRenderer>();
            if (!renderer) return;
            var materials = renderer.sharedMaterials;
            if (style.FaceSlot >= materials.Length) return;
            renderer.sharedMaterials = PlateFaces.Dress(style, materials, Record.font, Record.size, Record.name);
            FaceKey = PlateFaces.Key(style.Key, Record.font, Record.size, Record.name);
            PlateScaling.Apply(this, PlateData.SavedScale(Record.scale));
        }

        private void OnDestroy() => Live.Remove(this);
    }

    internal static class PlateScaling
    {
        private static readonly Dictionary<string, Mesh> meshes = new Dictionary<string, Mesh>();

        internal static void Apply(PlateItem plate, float scale)
        {
            if (!plate || Mathf.Approximately(scale, 1f)) return;
            try
            {
                var filter = plate.GetComponent<MeshFilter>();
                if (!filter || !filter.sharedMesh || !filter.sharedMesh.isReadable)
                {
                    Log.Warn("Plates: a plate's mesh can't be read, so it stays size 1.");
                    return;
                }
                filter.sharedMesh = Scaled(filter.sharedMesh, scale);
                var box = plate.GetComponent<BoxCollider>();
                if (box) { box.center *= scale; box.size *= scale; }
                var item = plate.GetComponent<ShipItem>();
                if (item)
                {
                    item.value = Value(item.value, scale);
                    item.inventoryScale /= scale;
                    if (scale > 1f) item.holdDistance *= scale;
                }
            }
            catch (Exception e) { Log.Warn("Plates: sizing a plate to " + scale + " failed; it stays size 1: " + e.Message); }
        }

        internal static int Value(int value, float scale) => Mathf.RoundToInt(value * scale);

        internal static int Value(int value, PlateRecord record) => record == null ? value : Value(value, PlateData.SavedScale(record.scale));

        internal static Mesh Scaled(Mesh source, float scale)
        {
            string key = source.GetInstanceID() + "/" + scale.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            if (meshes.TryGetValue(key, out var mesh) && mesh) return mesh;
            mesh = Object.Instantiate(source);
            mesh.name = source.name + " x" + scale;
            var vertices = mesh.vertices;
            for (int i = 0; i < vertices.Length; i++) vertices[i] *= scale;
            mesh.vertices = vertices;
            mesh.RecalculateBounds();
            meshes[key] = mesh;
            return mesh;
        }
    }

    internal static class Plates
    {
        internal static PlateRecord RecordOf(int instanceId) => instanceId == 0 ? null : State.Save.plates.Find(p => p.instanceId == instanceId);

        internal static bool Buy(Shipyard yard, PlateStyle style, string fontAsset, int size, float scale, int shipIndex)
        {
            var prefab = PlateBundle.Prefab(style);
            if (!prefab) { Notify.Show("Name plates are\nnot available."); return false; }
            var documents = Shipyards.Documents(yard);
            if (!documents) return false;
            scale = PlateData.CleanScale(scale);
            int currency = Mathf.Clamp(yard.region, 0, Fees.PlatePrice.Length - 1);
            if (!Money.Pay(currency, Fees.PlatePriceAt(currency, scale))) return false;
            var record = new PlateRecord { style = style.Key, name = Ships.NameOf(shipIndex), font = fontAsset, size = size, shipIndex = shipIndex, scale = scale };
            TableSpot(documents.transform, BottomOf(prefab.GetComponent<MeshFilter>().sharedMesh, scale), out Vector3 position, out Quaternion rotation);
            var plate = Object.Instantiate(prefab, position, rotation);
            (plate.GetComponent<PlateItem>() ?? plate.AddComponent<PlateItem>()).Record = record;
            plate.GetComponent<ShipItem>().sold = true;
            var saveable = plate.GetComponent<SaveablePrefab>();
            saveable.RegisterToSave();
            record.instanceId = saveable.instanceId;
            if (FloatingOriginManager.instance) plate.transform.SetParent(FloatingOriginManager.instance.transform, true);
            State.Save.plates.Add(record);
            Log.Info("Bought a " + style.Key + " plate \"" + record.name + "\" (" + fontAsset + ", size " + size + ", plate size " + PlateData.ScaleText(scale) +
                ", " + Fees.PlatePriceAt(currency, scale) + " " + Money.Short[currency] + ", instance " + record.instanceId + ").");
            Notify.Show("Your name plate is ready\non the documents.");
            return true;
        }

        internal static readonly Vector3 OnDocuments = new Vector3(0f, 0f, 0.05f);
        internal const float StackStep = 0.08f;

        internal static void TableSpot(Transform documents, float plateBottom, out Vector3 position, out Quaternion rotation)
        {
            Vector3 viewer = Refs.observerMirror ? Refs.observerMirror.transform.position : documents.position - documents.up;
            Vector3 toPlayer = viewer - documents.position;
            toPlayer.y = 0f;
            toPlayer = toPlayer.sqrMagnitude > 0.01f ? toPlayer.normalized : Vector3.forward;
            rotation = Quaternion.LookRotation(-toPlayer, Vector3.up);
            Vector3 foot = documents.TransformPoint(OnDocuments);
            int before = 0;
            foreach (var plate in PlateItem.Live)
            {
                if (!plate) continue;
                var off = plate.transform.position - foot;
                if (new Vector2(off.x, off.z).magnitude < 0.6f && off.y > -0.05f && off.y < 6f) before++;
            }
            position = foot + Vector3.up * plateBottom - toPlayer * (StackStep * before);
        }

        internal static float BottomOf(Mesh mesh, float scale) => mesh ? (mesh.bounds.extents.y - mesh.bounds.center.y) * scale : 0.25f * scale;
    }

    internal static class PlateRegions
    {
        internal const int AllRegions = 0b111;
        private static readonly string[] Names = { "Al'Ankh", "Emerald", "Aestrin" };

        internal static bool UnlockVisited => Plugin.UnlockVisitedPlates != null && Plugin.UnlockVisitedPlates.Value;

        internal static bool Visited(int mask, int region) => region >= 0 && region < Names.Length && (mask & (1 << region)) != 0;

        internal static int Mark(int mask, int region) => region >= 0 && region < Names.Length ? mask | (1 << region) : mask;

        internal static List<int> SoldAt(int yardRegion, int visited, bool unlock)
        {
            var sold = new List<int>();
            for (int i = 0; i < PlateData.Styles.Length; i++)
            {
                int region = PlateData.Styles[i].Region;
                if (region == yardRegion || unlock && Visited(visited, region)) sold.Add(i);
            }
            return sold;
        }

        internal static List<int> SoldAt(Shipyard yard) => SoldAt(yard.region, State.Save.visitedRegions, UnlockVisited);

        internal static void Visit(Shipyard yard)
        {
            if (!yard || State.Off) return;
            int mask = Mark(State.Save.visitedRegions, yard.region);
            if (mask == State.Save.visitedRegions) return;
            State.Save.visitedRegions = mask;
            Log.Info("Visited the " + Names[yard.region] + " region (" + (Shipyards.PortOf(yard) ?? yard.name) + " shipyard); its name plates are sold at every shipyard " +
                (UnlockVisited ? "now." : "once [Plates] Unlock visited regions is on."));
        }
    }

    internal sealed class PlateStyle
    {
        internal string Key, Title;
        internal int Region;
        internal int PrefabIndex, FaceSlot, CanvasWidth, CanvasHeight, BasePixels;
        internal int LettersSlot = -1;
        internal int[] LettersRect;
        internal bool Ornaments;
        internal float Width, Height;
        internal float BoxX, BoxY, BoxWidth, BoxHeight, EllipseX, EllipseY, CameraDistance, LookY;

        internal bool BrassLetters => LettersSlot >= 0 && LettersRect != null;
    }

    internal sealed class PlateFont
    {
        internal string Button, Asset;
        internal float StrokeWeight, LabelScale = 1f;
    }

    internal static class PlateData
    {
        internal const int MinSize = 1, MaxSize = 24, DefaultSize = 10;

        internal static readonly float[] Scales =
        {
            0.8f, 0.9f, 1f, 1.1f, 1.2f, 1.3f, 1.4f, 1.5f, 1.6f, 1.7f, 1.8f, 1.9f, 2f,
            2.2f, 2.4f, 2.6f, 2.8f, 3f, 3.2f, 3.4f, 3.6f, 3.8f, 4f, 4.2f, 4.4f, 4.6f, 4.8f, 5f,
        };
        internal const int DefaultScaleStep = 2;

        internal static int ScaleStep(float scale)
        {
            if (float.IsNaN(scale) || scale <= 0f) return DefaultScaleStep;
            int best = DefaultScaleStep;
            for (int i = 0; i < Scales.Length; i++)
                if (Math.Abs(Scales[i] - scale) < Math.Abs(Scales[best] - scale)) best = i;
            return best;
        }

        internal static float CleanScale(float scale) => Scales[ScaleStep(scale)];

        internal static float SavedScale(float scale) =>
            float.IsNaN(scale) || scale <= 0f ? Scales[DefaultScaleStep] : Mathf.Clamp(scale, Scales[0], Scales[Scales.Length - 1]);

        internal static string ScaleText(float scale) => CleanScale(scale).ToString("0.#", CultureInfo.InvariantCulture);

        internal static string SizeText(PlateStyle style, float scale, string times = " × ")
        {
            float k = CleanScale(scale);
            return (style.Width * k).ToString("0.00", CultureInfo.InvariantCulture) + times + (style.Height * k).ToString("0.00", CultureInfo.InvariantCulture) + " m";
        }

        internal static readonly PlateStyle[] Styles =
        {
            new PlateStyle
            {
                Key = "alankh", Region = 0, Title = "Al'Ankh Copper Star", PrefabIndex = 650, FaceSlot = 0, Ornaments = true,
                CanvasWidth = 1800, CanvasHeight = 420, BasePixels = 185, BoxX = 185.1f, BoxY = 43.3f, BoxWidth = 1429.8f, BoxHeight = 333.3f,
                Width = 0.8f, Height = 0.1867f, CameraDistance = 1.28f, LookY = 0f,
            },
            new PlateStyle
            {
                Key = "alankh_rope", Region = 0, Title = "Al'Ankh Rope Plaque", PrefabIndex = 653, FaceSlot = 0, Ornaments = true,
                CanvasWidth = 1600, CanvasHeight = 800, BasePixels = 150, BoxX = 179.5f, BoxY = 116.7f, BoxWidth = 1240.9f, BoxHeight = 566.7f,
                EllipseX = 583.2f, EllipseY = 255f,
                Width = 0.6343f, Height = 0.3343f, CameraDistance = 1.03f, LookY = 0f,
            },
            new PlateStyle
            {
                Key = "aestrin", Region = 2, Title = "Aestrin Brass Anchor", PrefabIndex = 651, FaceSlot = 0, Ornaments = false,
                CanvasWidth = 1928, CanvasHeight = 711, BasePixels = 200, BoxX = 77.9f, BoxY = 260.1f, BoxWidth = 1772.3f, BoxHeight = 360f,
                LettersSlot = 4, LettersRect = new[] { 41, 224, 1846, 433 },
                Width = 0.9273f, Height = 0.3391f, CameraDistance = 1.48f, LookY = 0f,
            },
            new PlateStyle
            {
                Key = "aestrin_quarter", Region = 2, Title = "Aestrin Quarter Board", PrefabIndex = 654, FaceSlot = 0, Ornaments = true,
                CanvasWidth = 2200, CanvasHeight = 600, BasePixels = 150, BoxX = 384f, BoxY = 160f, BoxWidth = 1431.9f, BoxHeight = 280f,
                Width = 1.085f, Height = 0.226f, CameraDistance = 1.64f, LookY = 0f,
            },
            new PlateStyle
            {
                Key = "emerald", Region = 1, Title = "Emerald Lacquered Red", PrefabIndex = 652, FaceSlot = 0, Ornaments = true,
                CanvasWidth = 1660, CanvasHeight = 388, BasePixels = 170, BoxX = 233.2f, BoxY = 39.9f, BoxWidth = 1193.6f, BoxHeight = 297.8f,
                LettersSlot = 3, LettersRect = new[] { 203, 10, 1254, 358 },
                Width = 0.86f, Height = 0.2752f, CameraDistance = 1.37f, LookY = 0f,
            },
            new PlateStyle
            {
                Key = "emerald_torii", Region = 1, Title = "Emerald Torii", PrefabIndex = 655, FaceSlot = 2, Ornaments = false,
                CanvasWidth = 1100, CanvasHeight = 440, BasePixels = 130, BoxX = 43.6f, BoxY = 87.2f, BoxWidth = 1012.8f, BoxHeight = 244.4f,
                Width = 0.9045f, Height = 0.4277f, CameraDistance = 1.45f, LookY = 0.025f,
            },
        };

        internal static PlateStyle Style(string key)
        {
            foreach (var style in Styles) if (style.Key == key) return style;
            return Styles[0];
        }

        internal static PlateStyle StyleOfPrefab(int prefabIndex)
        {
            foreach (var style in Styles) if (style.PrefabIndex == prefabIndex) return style;
            return null;
        }

        internal static readonly PlateFont[] Fonts =
        {
            new PlateFont { Button = "Immortal", Asset = "IMMORTAL", StrokeWeight = 1.0f, LabelScale = 1.0f },
            new PlateFont { Button = "Architects Daughter", Asset = "ArchitectsDaughter", StrokeWeight = 0.55f, LabelScale = 0.74f },
            new PlateFont { Button = "Kaushan Script", Asset = "KaushanScript-Regular", StrokeWeight = 0.8f, LabelScale = 0.9f },
            new PlateFont { Button = "Callimundial", Asset = "Callimundial", StrokeWeight = 0.8f, LabelScale = 0.95f },
            new PlateFont { Button = "Polo", Asset = "Polo-SemiBold", StrokeWeight = 0.85f, LabelScale = 1.0f },
            new PlateFont { Button = "Alex Brush", Asset = "AlexBrush-Regular", StrokeWeight = 0.4f, LabelScale = 1.2f },
        };

        internal static PlateFont Font(string asset)
        {
            foreach (var font in Fonts) if (font.Asset == asset) return font;
            return Fonts[0];
        }
    }

    internal static class PlateBundle
    {
        internal const string FileName = "dogeggz.shipwrighttransport.assets";
        private static AssetBundle bundle;
        private static readonly Dictionary<int, GameObject> prefabs = new Dictionary<int, GameObject>();
        private static readonly Dictionary<string, byte[]> inputs = new Dictionary<string, byte[]>();
        private static readonly HashSet<Shader> bundleShaders = new HashSet<Shader>();

        internal static bool Loaded => prefabs.Count == PlateData.Styles.Length;

        internal static Shader GameStandard { get; private set; }

        internal static void Load(string pluginDirectory)
        {
            string path = Path.Combine(Path.Combine(pluginDirectory, "assets"), FileName);
            if (!File.Exists(path)) { Log.Error("Plates: " + path + " is missing, so there are no name plates."); return; }
            bundle = AssetBundle.LoadFromFile(path);
            if (!bundle) { Log.Error("Plates: " + path + " could not be loaded."); return; }
            foreach (var prefab in bundle.LoadAllAssets<GameObject>())
            {
                var saveable = prefab.GetComponent<SaveablePrefab>();
                if (!saveable || PlateData.StyleOfPrefab(saveable.prefabIndex) == null) continue;
                if (!prefab.GetComponent<PlateItem>()) prefab.AddComponent<PlateItem>();
                prefabs[saveable.prefabIndex] = prefab;
            }
            foreach (var material in StandardMaterials()) bundleShaders.Add(material.shader);
            if (Loaded) Log.Info("Plates: bundle loaded, prefabs 650-655.");
            else Log.Error("Plates: the bundle has " + prefabs.Count + " of the " + PlateData.Styles.Length + " plate prefabs.");
        }

        internal static GameObject Prefab(PlateStyle style) => prefabs.TryGetValue(style.PrefabIndex, out var prefab) ? prefab : null;

        internal static void UseGameShader(PrefabsDirectory directory)
        {
            try
            {
                var materials = StandardMaterials();
                if (!directory || materials.Count == 0) return;
                Shader game = null;
                string from = null;
                var list = directory.directory ?? new GameObject[0];
                for (int i = 0; i < list.Length && !game; i++)
                {
                    if (!list[i] || list[i].GetComponent<PlateItem>()) continue;
                    foreach (var renderer in list[i].GetComponentsInChildren<Renderer>(true))
                    {
                        foreach (var material in renderer.sharedMaterials)
                        {
                            if (!material || !material.shader || material.shader.name != "Standard" || bundleShaders.Contains(material.shader)) continue;
                            game = material.shader;
                            from = "prefab " + i + " '" + list[i].name + "', material '" + material.name + "'";
                            break;
                        }
                        if (game) break;
                    }
                }
                if (!game)
                {
                    Log.Warn("Plates: no game item has a material on the game's Standard shader, so the plates keep the bundle's, which the fog doesn't cover.");
                    return;
                }
                GameStandard = game;
                int switched = 0, same = 0;
                foreach (var material in materials)
                {
                    if (material.shader != game)
                    {
                        var keywords = material.shaderKeywords;
                        int queue = material.renderQueue;
                        material.shader = game;
                        material.shaderKeywords = keywords;
                        if (material.renderQueue != queue) material.renderQueue = queue;
                        switched++;
                    }
                    if (material.shader && material.shader.GetInstanceID() == game.GetInstanceID()) same++;
                }
                if (same < materials.Count)
                    Log.Error("Plates: only " + same + " of the " + materials.Count + " plate materials use the game's Standard shader (from " + from + ").");
                else if (switched > 0)
                    Log.Info("Plates: " + switched + " of their " + materials.Count + " materials now use the game's Standard shader (from " + from + "), so the fog covers them; each checked.");
            }
            catch (Exception e) { Log.Error("Plates: switching to the game's Standard shader failed: " + e); }
        }

        private static List<Material> StandardMaterials()
        {
            var materials = new List<Material>();
            foreach (var prefab in prefabs.Values)
                foreach (var renderer in prefab.GetComponentsInChildren<Renderer>(true))
                    foreach (var material in renderer.sharedMaterials)
                        if (material && material.shader && material.shader.name == "Standard" && !materials.Contains(material)) materials.Add(material);
            return materials;
        }

        internal static void Register(PrefabsDirectory directory)
        {
            if (!directory || prefabs.Count == 0) return;
            var list = directory.directory ?? new GameObject[0];
            int needed = 0;
            foreach (int index in prefabs.Keys) needed = Math.Max(needed, index + 1);
            if (list.Length < needed)
            {
                var grown = new GameObject[needed];
                Array.Copy(list, grown, list.Length);
                list = grown;
            }
            foreach (var pair in prefabs)
            {
                if (list[pair.Key] && list[pair.Key] != pair.Value)
                    Log.Warn("Plates: prefab index " + pair.Key + " held '" + list[pair.Key].name + "'; the name plate takes it.");
                list[pair.Key] = pair.Value;
            }
            directory.directory = list;
        }

        internal static byte[] FaceWood(PlateStyle style) => Input(style.Key + "-face-wood", style, false);

        internal static byte[] Ornaments(PlateStyle style) => style.Ornaments ? Input(style.Key + "-ornaments", style, true) : null;

        private static byte[] Input(string name, PlateStyle style, bool mask)
        {
            if (inputs.TryGetValue(name, out var cached)) return cached;
            byte[] bytes = null;
            try
            {
                var texture = bundle ? bundle.LoadAsset<Texture2D>(name) : null;
                if (!texture || texture.width != style.CanvasWidth || texture.height != style.CanvasHeight)
                    Log.Error("Plates: the bundle's " + name + " is missing or not " + style.CanvasWidth + " x " + style.CanvasHeight + ".");
                else
                {
                    int w = texture.width, h = texture.height;
                    var pixels = texture.GetPixels32();
                    bytes = new byte[w * h * (mask ? 1 : 4)];
                    for (int y = 0; y < h; y++)
                    {
                        int source = (h - 1 - y) * w;
                        for (int x = 0; x < w; x++)
                        {
                            var p = pixels[source + x];
                            int i = y * w + x;
                            if (mask) bytes[i] = p.r;
                            else { bytes[i * 4] = p.r; bytes[i * 4 + 1] = p.g; bytes[i * 4 + 2] = p.b; bytes[i * 4 + 3] = p.a; }
                        }
                    }
                }
            }
            catch (Exception e) { Log.Error("Plates: reading the bundle's " + name + " failed: " + e.Message); bytes = null; }
            inputs[name] = bytes;
            return bytes;
        }
    }

    [HarmonyPatch(typeof(PrefabsDirectory), "Start")]
    internal static class PlateRegistrationPatch
    {
        [HarmonyPriority(Priority.Last)]
        private static void Prefix(PrefabsDirectory __instance)
        {
            PlateBundle.UseGameShader(__instance);
            PlateBundle.Register(__instance);
        }
    }

    internal static class PlateFaces
    {
        private sealed class Face
        {
            internal Material Material, Letters;
            internal Texture2D Albedo, Normal, LettersTexture;
            internal volatile bool Carved, Failed;
            internal bool Dropped, Skipped;
            internal byte[] AlbedoBytes, NormalBytes, LettersBytes;
            internal int Width, Height, LettersWidth, LettersHeight;
            internal bool Handed;
            internal float LastUse;
            internal readonly List<Action> Then = new List<Action>();
        }

        private static readonly Dictionary<string, Face> faces = new Dictionary<string, Face>();
        private static float nextEviction;

        internal static string Key(string style, string font, int size, string name) => style + "|" + font + "|" + size + "|" + name;

        internal static Material[] Dress(PlateStyle style, Material[] materials, string fontAsset, int size, string name)
        {
            bool letters = style.BrassLetters && style.LettersSlot < materials.Length;
            var face = FaceFor(style, materials[style.FaceSlot], letters ? materials[style.LettersSlot] : null, fontAsset, size, name);
            materials[style.FaceSlot] = face.Material;
            if (letters && face.Letters) materials[style.LettersSlot] = face.Letters;
            return materials;
        }

        private static Face FaceFor(PlateStyle style, Material template, Material lettersTemplate, string fontAsset, int size, string name)
        {
            string key = Key(style.Key, fontAsset, size, name);
            bool made = !faces.TryGetValue(key, out var face) || !face.Material;
            if (made)
            {
                face = new Face();
                faces[key] = face;
                face.Material = template ? new Material(template) : new Material(PlateBundle.GameStandard ? PlateBundle.GameStandard : Shader.Find("Standard"));
                face.Material.name = "Shipwright plate face " + key;
                if (lettersTemplate) face.Letters = new Material(lettersTemplate) { name = "Shipwright plate letters " + key };
            }
            if (made || Restarts(face))
            {
                try { Start(face, style, fontAsset, size, name); }
                catch (Exception e)
                {
                    face.Failed = true;
                    face.Carved = true;
                    Log.Error("Plates: carving \"" + name + "\" failed: " + e);
                }
            }
            face.LastUse = Time.unscaledTime;
            return face;
        }

        private static bool Restarts(Face face)
        {
            lock (carves)
            {
                bool again = face.Skipped;
                face.Dropped = face.Skipped = false;
                return again;
            }
        }

        internal static void Drop(string key)
        {
            if (key == null || !faces.TryGetValue(key, out var face) || face.Carved) return;
            foreach (var plate in PlateItem.Live) if (plate && plate.FaceKey == key) return;
            lock (carves) face.Dropped = true;
        }

        private static bool Skips(Face face)
        {
            lock (carves) return face.Skipped = face.Dropped;
        }

        internal static void WhenDone(PlateStyle style, string fontAsset, int size, string name, Action done)
        {
            if (!faces.TryGetValue(Key(style.Key, fontAsset, size, name), out var face) || face.Handed) { done(); return; }
            face.Then.Add(done);
        }

        internal static bool Done(string key) => faces.TryGetValue(key, out var face) && face.Handed;

        private static void Start(Face face, PlateStyle style, string fontAsset, int size, string name)
        {
            byte[] woodRgba = PlateBundle.FaceWood(style);
            if (woodRgba == null) { face.Failed = true; face.Carved = true; return; }
            var font = Fonts.Find(fontAsset) ?? Fonts.Find("IMMORTAL");
            int w = style.CanvasWidth, h = style.CanvasHeight;
            int px = style.BasePixels;
            reusedAt = Time.unscaledTime;
            byte[] rendered = font ? NameMask(font, name, style, size, Reused, out px) : null;
            var ornaments = PlateBundle.Ornaments(style);
            bool letters = face.Letters;
            float sigma = Carving.BlurSigma(px, PlateData.Font(fontAsset).StrokeWeight);
            face.Width = w;
            face.Height = h;
            if (letters) { face.LettersWidth = style.LettersRect[2]; face.LettersHeight = style.LettersRect[3]; }
            QueueCarve(_ =>
            {
                if (Skips(face)) { Reused.Give(rendered); return; }
                try
                {
                    CarveFace(rendered, woodRgba, ornaments, w, h, sigma, letters ? style.LettersRect : null, Reused, out byte[] albedo, out byte[] normal, out byte[] lettersBytes);
                    face.LettersBytes = lettersBytes;
                    face.AlbedoBytes = albedo;
                    face.NormalBytes = normal;
                }
                catch (Exception e) { face.Failed = true; Log.Error("Plates: carving failed: " + e); }
                face.Carved = true;
            });
        }

        internal static void CarveFace(byte[] rendered, byte[] wood, byte[] ornaments, int w, int h, float sigma, int[] lettersRect, Carving.Pool pool,
            out byte[] albedo, out byte[] normal, out byte[] letters)
        {
            int count = w * h;
            byte[] mask = pool != null ? pool.Bytes(count) : new byte[count];
            if (rendered != null) MaskOf(rendered, w, h, mask);
            else if (pool != null) Array.Clear(mask, 0, count);
            if (pool != null) pool.Give(rendered);
            letters = null;
            if (lettersRect != null)
            {
                int length = lettersRect[2] * lettersRect[3] * 4;
                letters = BottomUp(Carving.Letters(mask, w, h, lettersRect, pool != null ? pool.Bytes(length) : new byte[length]), lettersRect[2], lettersRect[3]);
            }
            if (ornaments != null)
                for (int i = 0; i < count; i++)
                    if (ornaments[i] > mask[i]) mask[i] = ornaments[i];
            albedo = pool != null ? pool.Bytes(count * 4) : new byte[count * 4];
            normal = pool != null ? pool.Bytes(count * 4) : new byte[count * 4];
            Carving.Carve(wood, mask, w, h, sigma, albedo, normal, pool);
            if (pool != null) pool.Give(mask);
            BottomUp(albedo, w, h);
            BottomUp(normal, w, h);
        }

        private static readonly Carving.Pool Reused = new Carving.Pool();
        private static float reusedAt;

        private static readonly Queue<WaitCallback> carves = new Queue<WaitCallback>();
        private static bool carving;

        private static void QueueCarve(WaitCallback carve)
        {
            lock (carves)
            {
                carves.Enqueue(carve);
                if (carving) return;
                carving = true;
            }
            ThreadPool.QueueUserWorkItem(CarveInTurn);
        }

        private static void CarveInTurn(object state)
        {
            while (true)
            {
                WaitCallback carve;
                lock (carves)
                {
                    if (carves.Count == 0) { carving = false; return; }
                    carve = carves.Dequeue();
                }
                try { carve(null); }
                catch (Exception e) { Log.Error("Plates: a carving failed: " + e); }
            }
        }

        internal static void Tick()
        {
            foreach (var face in faces.Values)
            {
                if (face.Handed || !face.Carved) continue;
                face.Handed = true;
                if (!face.Failed && face.AlbedoBytes != null)
                {
                    try
                    {
                        face.Albedo = Upload(face.AlbedoBytes, face.Width, face.Height, false);
                        face.Normal = Upload(face.NormalBytes, face.Width, face.Height, true);
                        if (face.Material)
                        {
                            face.Material.SetTexture("_MainTex", face.Albedo);
                            face.Material.SetTexture("_BumpMap", face.Normal);
                            face.Material.EnableKeyword("_NORMALMAP");
                            face.Material.SetFloat("_BumpScale", 1f);
                        }
                        if (face.LettersBytes != null && face.Letters)
                        {
                            face.LettersTexture = Upload(face.LettersBytes, face.LettersWidth, face.LettersHeight, false);
                            face.Letters.SetTexture("_MainTex", face.LettersTexture);
                        }
                    }
                    catch (Exception e) { face.Failed = true; Log.Error("Plates: uploading a face failed: " + e); }
                }
                Reused.Give(face.AlbedoBytes);
                Reused.Give(face.NormalBytes);
                Reused.Give(face.LettersBytes);
                reusedAt = Time.unscaledTime;
                face.AlbedoBytes = face.NormalBytes = face.LettersBytes = null;
                foreach (var done in face.Then)
                {
                    try { done(); } catch (Exception e) { Log.Error("Plates: " + e); }
                }
                face.Then.Clear();
                break;
            }
            if (Time.unscaledTime >= nextEviction)
            {
                nextEviction = Time.unscaledTime + 10f;
                Evict();
                if (Time.unscaledTime - reusedAt > 30f) Reused.Clear();
            }
        }

        internal static byte[] BottomUp(byte[] rgba, int width, int height)
        {
            int stride = width * 4;
            var row = new byte[stride];
            for (int top = 0, bottom = height - 1; top < bottom; top++, bottom--)
            {
                Buffer.BlockCopy(rgba, top * stride, row, 0, stride);
                Buffer.BlockCopy(rgba, bottom * stride, rgba, top * stride, stride);
                Buffer.BlockCopy(row, 0, rgba, bottom * stride, stride);
            }
            return rgba;
        }

        internal static byte[] MaskOf(byte[] rgba, int width, int height, byte[] mask)
        {
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    mask[(height - 1 - y) * width + x] = rgba[(y * width + x) * 4];
            return mask;
        }

        private static Texture2D Upload(byte[] rgba, int width, int height, bool linear)
        {
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, true, linear);
            var data = texture.GetRawTextureData<byte>();
            NativeArray<byte>.Copy(rgba, data, width * height * 4);
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.Apply(true, true);
            return texture;
        }

        private static readonly HashSet<string> used = new HashSet<string>();
        private static readonly List<string> gone = new List<string>();

        private static void Evict()
        {
            if (faces.Count == 0) return;
            used.Clear();
            gone.Clear();
            foreach (var plate in PlateItem.Live) if (plate && plate.FaceKey != null) used.Add(plate.FaceKey);
            if (PlatePreview.ShownKey != null) used.Add(PlatePreview.ShownKey);
            foreach (var pair in faces)
            {
                var face = pair.Value;
                if (used.Contains(pair.Key) || !face.Handed && !face.Skipped || Time.unscaledTime - face.LastUse < 10f) continue;
                if (face.Albedo) Object.Destroy(face.Albedo);
                if (face.Normal) Object.Destroy(face.Normal);
                if (face.LettersTexture) Object.Destroy(face.LettersTexture);
                if (face.Material) Object.Destroy(face.Material);
                if (face.Letters) Object.Destroy(face.Letters);
                gone.Add(pair.Key);
            }
            foreach (var key in gone) faces.Remove(key);
        }

        internal struct Metrics
        {
            internal float Advance, InkLeft, InkRight, InkTop, InkBottom;
            internal float InkWidth => InkRight - InkLeft;
        }

        internal static Metrics Measure(Font font, string text, int px)
        {
            var metrics = new Metrics { InkLeft = float.MaxValue, InkRight = float.MinValue, InkTop = float.MinValue, InkBottom = float.MaxValue };
            foreach (char c in text)
            {
                if (!font.GetCharacterInfo(c, out CharacterInfo info, px)) continue;
                float pen = metrics.Advance;
                metrics.Advance += info.advance;
                if (info.maxY == info.minY) continue;
                metrics.InkLeft = Math.Min(metrics.InkLeft, pen + info.minX);
                metrics.InkRight = Math.Max(metrics.InkRight, pen + info.maxX);
                metrics.InkTop = Math.Max(metrics.InkTop, info.maxY);
                metrics.InkBottom = Math.Min(metrics.InkBottom, info.minY);
            }
            if (metrics.InkTop < metrics.InkBottom) metrics.InkTop = metrics.InkBottom = 0f;
            if (metrics.InkRight < metrics.InkLeft) metrics.InkLeft = metrics.InkRight = 0f;
            return metrics;
        }

        private static float Fit(Metrics m, PlateStyle style) =>
            Carving.Fit(m.InkWidth, m.InkTop - m.InkBottom, style.BoxWidth, style.BoxHeight, style.EllipseX, style.EllipseY);

        private static bool Fits(Font font, string name, PlateStyle style, int size)
        {
            int px = Carving.SizePixels(style.BasePixels, size);
            font.RequestCharactersInTexture(name, px);
            return Fit(Measure(font, name, px), style) >= 1f;
        }

        internal static int MaxFittingSize(PlateStyle style, string fontAsset, string name)
        {
            var font = Fonts.Find(fontAsset);
            if (!font || string.IsNullOrEmpty(name)) return PlateData.MaxSize;
            int px = style.BasePixels;
            font.RequestCharactersInTexture(name, px);
            var m = Measure(font, name, px);
            int size = Carving.MaxFittingSize(style.BasePixels, m.InkWidth / px, (m.InkTop - m.InkBottom) / px, style.BoxWidth, style.BoxHeight,
                style.EllipseX, style.EllipseY);
            while (size > PlateData.MinSize && !Fits(font, name, style, size)) size--;
            return size;
        }

        internal static byte[] NameMask(Font font, string name, PlateStyle style, int size, Carving.Pool pool, out int px)
        {
            int w = style.CanvasWidth, h = style.CanvasHeight;
            px = Carving.SizePixels(style.BasePixels, size);
            font.RequestCharactersInTexture(name, px);
            var m = Measure(font, name, px);
            float fit = Fit(m, style);
            if (fit < 1f)
            {
                px = Math.Max(1, (int)Math.Floor(px * fit));
                font.RequestCharactersInTexture(name, px);
                m = Measure(font, name, px);
            }
            float pen = style.BoxX + style.BoxWidth / 2f - (m.InkLeft + m.InkRight) / 2f;
            float baseline = style.BoxY + style.BoxHeight / 2f + (m.InkTop + m.InkBottom) / 2f;
            var read = TextPixels.Render(font, name, px, w, h, pen, baseline);
            try
            {
                var rgba = pool.Bytes(w * h * 4);
                NativeArray<byte>.Copy(read.GetRawTextureData<byte>(), rgba, w * h * 4);
                return rgba;
            }
            finally { Object.Destroy(read); }
        }
    }

    internal static class Carving
    {
        internal const float DepthDark = 0.72f, NormalStrength = 8f;

        internal static float Fit(float inkWidth, float inkHeight, float boxWidth, float boxHeight, float ellipseX = 0f, float ellipseY = 0f)
        {
            float fit = 1f;
            if (inkWidth > 0f) fit = Math.Min(fit, boxWidth * 0.94f / inkWidth);
            if (inkHeight > 0f) fit = Math.Min(fit, boxHeight * 0.9f / inkHeight);
            if (ellipseX > 0f && ellipseY > 0f && (inkWidth > 0f || inkHeight > 0f))
            {
                float u = inkWidth / (2f * ellipseX), v = inkHeight / (2f * ellipseY);
                fit = Math.Min(fit, 1f / (float)Math.Sqrt(u * u + v * v));
            }
            return fit;
        }

        internal static int SizePixels(int basePixels, int size) => (int)Math.Floor(basePixels * size / 10.0);

        internal static int MaxFittingSize(int basePixels, float widthPerPixel, float inkPerPixel, float boxWidth, float boxHeight,
            float ellipseX = 0f, float ellipseY = 0f)
        {
            for (int size = PlateData.MaxSize; size > 1; size--)
            {
                int px = SizePixels(basePixels, size);
                if (Fit(widthPerPixel * px, inkPerPixel * px, boxWidth, boxHeight, ellipseX, ellipseY) >= 1f) return size;
            }
            return 1;
        }

        internal static float BlurSigma(int fittedPixels, float strokeWeight) => Math.Max(1.2f, fittedPixels * 0.045f * strokeWeight);

        internal static float[] Kernel(float sigma)
        {
            int radius = (int)Math.Ceiling(3f * sigma);
            var kernel = new float[2 * radius + 1];
            float sum = 0f;
            for (int i = 0; i < kernel.Length; i++)
            {
                float d = i - radius;
                kernel[i] = (float)Math.Exp(-d * d / (2f * sigma * sigma));
                sum += kernel[i];
            }
            for (int i = 0; i < kernel.Length; i++) kernel[i] /= sum;
            return kernel;
        }

        internal static float Depth(float mask, float blurred) => mask * Math.Min(1f, 1.6f * blurred);

        internal static void Albedo(byte r, byte g, byte b, float depth, out byte outR, out byte outG, out byte outB)
        {
            float k = 1f - DepthDark * (float)Math.Pow(depth, 0.8);
            outR = Clamp(r * k + 18f * depth);
            outG = Clamp(g * k + 10f * depth);
            outB = Clamp(b * k + 4f * depth);
        }

        internal static void Normal(float left, float right, float up, float down, out byte outR, out byte outG, out byte outB)
        {
            float du = (-right - -left) * 0.5f * NormalStrength;
            float dv = -(-down - -up) * 0.5f * NormalStrength;
            float x = -du, y = -dv, z = 1f;
            float length = (float)Math.Sqrt(x * x + y * y + z * z);
            outR = Clamp((x / length * 0.5f + 0.5f) * 255f);
            outG = Clamp((y / length * 0.5f + 0.5f) * 255f);
            outB = Clamp((z / length * 0.5f + 0.5f) * 255f);
        }

        private static byte Clamp(float v) => (byte)(v <= 0f ? 0 : v >= 255f ? 255 : (int)Math.Round(v));

        internal static byte[] Letters(byte[] mask, int width, int height, int[] rect) => Letters(mask, width, height, rect, new byte[rect[2] * rect[3] * 4]);

        internal static byte[] Letters(byte[] mask, int width, int height, int[] rect, byte[] rgba)
        {
            int rx = rect[0], ry = rect[1], rw = rect[2], rh = rect[3];
            for (int y = 0; y < rh; y++)
            {
                int sy = ry + y;
                for (int x = 0; x < rw; x++)
                {
                    int sx = rx + x, i = (y * rw + x) * 4;
                    rgba[i] = rgba[i + 1] = rgba[i + 2] = 255;
                    rgba[i + 3] = sx >= 0 && sx < width && sy >= 0 && sy < height ? mask[sy * width + sx] : (byte)0;
                }
            }
            return rgba;
        }

        internal static void Carve(byte[] wood, byte[] mask, int width, int height, float sigma, out byte[] albedo, out byte[] normal)
        {
            albedo = new byte[width * height * 4];
            normal = new byte[width * height * 4];
            Carve(wood, mask, width, height, sigma, albedo, normal, null);
        }

        internal static void Carve(byte[] wood, byte[] mask, int width, int height, float sigma, byte[] albedo, byte[] normal, Pool pool)
        {
            int count = width * height;
            Buffer.BlockCopy(wood, 0, albedo, 0, Math.Min(wood.Length, count * 4));
            for (int i = 0; i < count; i++)
            {
                albedo[i * 4 + 3] = 255;
                normal[i * 4] = 128; normal[i * 4 + 1] = 128; normal[i * 4 + 2] = 255; normal[i * 4 + 3] = 255;
            }
            int minX = width, minY = height, maxX = -1, maxY = -1;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    if (mask[y * width + x] > 0)
                    {
                        if (x < minX) minX = x; if (x > maxX) maxX = x;
                        if (y < minY) minY = y; if (y > maxY) maxY = y;
                    }
            if (maxX < 0) return;
            var kernel = Kernel(sigma);
            int radius = kernel.Length / 2;
            int x0 = Math.Max(0, minX - radius), x1 = Math.Min(width - 1, maxX + radius);
            int y0 = Math.Max(0, minY - radius), y1 = Math.Min(height - 1, maxY + radius);
            int bw = x1 - x0 + 1, bh = y1 - y0 + 1;
            int box = bw * bh;
            var horizontal = pool != null ? pool.Floats(box) : new float[box];
            var depth = pool != null ? pool.Floats(box) : new float[box];
            if (pool != null) { Array.Clear(horizontal, 0, box); Array.Clear(depth, 0, box); }
            for (int y = 0; y < bh; y++)
            {
                int row = (y0 + y) * width;
                bool inked = false;
                for (int x = x0; x <= x1 && !inked; x++) inked = mask[row + x] > 0;
                if (!inked) continue;
                for (int x = 0; x < bw; x++)
                {
                    float sum = 0f;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int sx = x0 + x + k;
                        if (sx < 0 || sx >= width) continue;
                        byte m = mask[row + sx];
                        if (m == 0) continue;
                        sum += m / 255f * kernel[k + radius];
                    }
                    horizontal[y * bw + x] = sum;
                }
            }
            for (int y = 0; y < bh; y++)
                for (int x = 0; x < bw; x++)
                {
                    byte m = mask[(y0 + y) * width + x0 + x];
                    if (m == 0) continue;
                    float sum = 0f;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int sy = y + k;
                        if (sy < 0 || sy >= bh) continue;
                        sum += horizontal[sy * bw + x] * kernel[k + radius];
                    }
                    depth[y * bw + x] = Depth(m / 255f, sum);
                }
            for (int y = 0; y < bh; y++)
                for (int x = 0; x < bw; x++)
                {
                    float d = depth[y * bw + x];
                    int i = ((y0 + y) * width + x0 + x) * 4;
                    if (d > 0f) Albedo(wood[i], wood[i + 1], wood[i + 2], d, out albedo[i], out albedo[i + 1], out albedo[i + 2]);
                    float left = depth[y * bw + Math.Max(0, x - 1)], right = depth[y * bw + Math.Min(bw - 1, x + 1)];
                    float up = depth[Math.Max(0, y - 1) * bw + x], down = depth[Math.Min(bh - 1, y + 1) * bw + x];
                    if (left != 0f || right != 0f || up != 0f || down != 0f)
                        Normal(left, right, up, down, out normal[i], out normal[i + 1], out normal[i + 2]);
                }
            if (pool != null) { pool.Give(horizontal); pool.Give(depth); }
        }

        internal sealed class Pool
        {
            private const int MaxFreeBytes = 6, MaxFreeFloats = 2;
            private readonly object gate = new object();
            private readonly List<byte[]> bytes = new List<byte[]>();
            private readonly List<float[]> floats = new List<float[]>();

            internal byte[] Bytes(int length) { lock (gate) return Take(bytes, length) ?? new byte[length]; }
            internal float[] Floats(int length) { lock (gate) return Take(floats, length) ?? new float[length]; }
            internal void Give(byte[] array) { if (array != null) lock (gate) Keep(bytes, array, MaxFreeBytes); }
            internal void Give(float[] array) { if (array != null) lock (gate) Keep(floats, array, MaxFreeFloats); }
            internal int Free { get { lock (gate) return bytes.Count + floats.Count; } }
            internal void Clear() { lock (gate) { bytes.Clear(); floats.Clear(); } }

            private static T[] Take<T>(List<T[]> free, int length)
            {
                int best = -1;
                for (int i = 0; i < free.Count; i++)
                    if (free[i].Length >= length && (best < 0 || free[i].Length < free[best].Length)) best = i;
                if (best < 0) return null;
                var array = free[best];
                free.RemoveAt(best);
                return array;
            }

            private static void Keep<T>(List<T[]> free, T[] array, int max)
            {
                foreach (var kept in free) if (ReferenceEquals(kept, array)) return;
                free.Add(array);
                while (free.Count > max)
                {
                    int shortest = 0;
                    for (int i = 1; i < free.Count; i++) if (free[i].Length < free[shortest].Length) shortest = i;
                    free.RemoveAt(shortest);
                }
            }
        }
    }

    internal static class PlatePreview
    {
        private const int Width = 1024, Height = 665;
        private static readonly Quaternion Turn = Quaternion.AngleAxis(-2.86f, Vector3.right) * Quaternion.AngleAxis(8.02f, Vector3.up);
        private static readonly Color Ambient = new Color(0.3f, 0.29f, 0.27f);

        private static GameObject rig;
        private static Camera camera;
        private static MeshFilter subjectMesh;
        private static MeshRenderer subject;
        private static RenderTexture texture;
        private static Material shown;
        private static int layer = -1;
        private static int ticket;
        private static string shownStyle;

        internal static string ShownKey;

        internal static void Show(Renderer picture, PlateStyle style, string fontAsset, int size, string name)
        {
            if (!picture || !Prepare()) return;
            picture.sharedMaterial = shown;
            int mine = ++ticket;
            string key = PlateFaces.Key(style.Key, fontAsset, size, name);
            if (ShownKey != key) PlateFaces.Drop(ShownKey);
            ShownKey = key;
            var prefab = PlateBundle.Prefab(style);
            if (!prefab) return;
            subjectMesh.sharedMesh = prefab.GetComponent<MeshFilter>().sharedMesh;
            var materials = prefab.GetComponent<MeshRenderer>().sharedMaterials;
            if (style.FaceSlot < materials.Length) materials = PlateFaces.Dress(style, materials, fontAsset, size, name);
            subject.sharedMaterials = materials;
            if (PlateFaces.Done(key)) { Render(style); return; }
            if (shownStyle != style.Key) Render(style);
            PlateFaces.WhenDone(style, fontAsset, size, name, () => { if (mine == ticket && picture) Render(style); });
        }

        internal static void Release()
        {
            ticket++;
            PlateFaces.Drop(ShownKey);
            ShownKey = null;
            shownStyle = null;
            if (texture) texture.Release();
        }

        private static bool Prepare()
        {
            try
            {
                if (!rig) Build();
                if (!texture)
                {
                    texture = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
                    {
                        name = "Shipwright plate picture",
                        antiAliasing = 4,
                    };
                }
                if (!texture.IsCreated()) { texture.Create(); shownStyle = null; }
                camera.targetTexture = texture;
                if (!shown) shown = PictureMaterial();
                shown.mainTexture = texture;
                return true;
            }
            catch (Exception e)
            {
                Log.Error("Plate picture: " + e);
                return false;
            }
        }

        private static void Build()
        {
            if (layer < 0) layer = FreeLayer();
            rig = new GameObject("Shipwright plate picture") { layer = layer };
            rig.SetActive(false);
            Object.DontDestroyOnLoad(rig);
            rig.transform.position = new Vector3(0f, -2000f, 0f);

            var plate = new GameObject("plate") { layer = layer };
            plate.transform.SetParent(rig.transform, false);
            plate.transform.localRotation = Turn;
            subjectMesh = plate.AddComponent<MeshFilter>();
            subject = plate.AddComponent<MeshRenderer>();
            subject.shadowCastingMode = ShadowCastingMode.Off;
            subject.receiveShadows = false;
            subject.lightProbeUsage = LightProbeUsage.Off;
            subject.reflectionProbeUsage = ReflectionProbeUsage.Off;

            var eye = new GameObject("camera") { layer = layer };
            eye.transform.SetParent(rig.transform, false);
            camera = eye.AddComponent<Camera>();
            camera.enabled = false;
            camera.cullingMask = 1 << layer;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0f, 0f, 0f, 0f);
            camera.fieldOfView = 26f;
            camera.nearClipPlane = 0.05f;
            camera.farClipPlane = 10f;
            camera.aspect = Width / (float)Height;
            camera.renderingPath = RenderingPath.Forward;
            camera.allowHDR = false;
            camera.allowMSAA = true;
            camera.useOcclusionCulling = false;

            AddLight(rig.transform, "key", new Vector3(-4f, 5f, -4f), new Color(1f, 0.957f, 0.878f), 0.75f);
            AddLight(rig.transform, "fill", new Vector3(4f, 1f, -2f), new Color(0.749f, 0.831f, 1f), 0.16f);
        }

        private static void AddLight(Transform parent, string name, Vector3 from, Color colour, float intensity)
        {
            var go = new GameObject(name) { layer = layer };
            go.transform.SetParent(parent, false);
            go.transform.localPosition = from;
            go.transform.localRotation = Quaternion.LookRotation(-from);
            var light = go.AddComponent<Light>();
            light.type = LightType.Directional;
            light.color = colour;
            light.intensity = intensity;
            light.shadows = LightShadows.None;
            light.cullingMask = 1 << layer;
            light.renderMode = LightRenderMode.ForcePixel;
        }

        private static int FreeLayer()
        {
            for (int i = 31; i >= 8; i--)
                if (string.IsNullOrEmpty(LayerMask.LayerToName(i))) return i;
            Log.Warn("Plate picture: no free layer; using 31.");
            return 31;
        }

        private static Material PictureMaterial()
        {
            foreach (string name in new[] { "Unlit/Transparent", "Sprites/Default", "UI/Default" })
            {
                var shader = Shader.Find(name);
                if (!shader) continue;
                Log.Info("Plate picture shader: " + name + ".");
                return new Material(shader) { name = "Shipwright plate picture" };
            }
            Log.Warn("Plate picture: no transparent unlit shader found; using Standard.");
            return new Material(Shader.Find("Standard")) { name = "Shipwright plate picture" };
        }

        private static void Render(PlateStyle style)
        {
            if (!Prepare()) return;
            var eye = camera.transform;
            eye.localPosition = new Vector3(0.03f, 0.02f, -style.CameraDistance);
            eye.LookAt(rig.transform.TransformPoint(new Vector3(0f, style.LookY, 0f)));

            var lights = Object.FindObjectsOfType<Light>();
            var masks = new int[lights.Length];
            var ambientMode = RenderSettings.ambientMode;
            var ambientLight = RenderSettings.ambientLight;
            var ambientProbe = RenderSettings.ambientProbe;
            bool fog = RenderSettings.fog;
            try
            {
                for (int i = 0; i < lights.Length; i++)
                {
                    masks[i] = lights[i].cullingMask;
                    lights[i].cullingMask &= ~(1 << layer);
                }
                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = Ambient;
                var probe = new SphericalHarmonicsL2();
                probe.AddAmbientLight(Ambient);
                RenderSettings.ambientProbe = probe;
                RenderSettings.fog = false;
                rig.SetActive(true);
                camera.Render();
                shownStyle = style.Key;
            }
            catch (Exception e) { Log.Error("Plate picture: rendering failed: " + e); }
            finally
            {
                rig.SetActive(false);
                for (int i = 0; i < lights.Length; i++) if (lights[i]) lights[i].cullingMask = masks[i];
                RenderSettings.ambientMode = ambientMode;
                RenderSettings.ambientLight = ambientLight;
                RenderSettings.ambientProbe = ambientProbe;
                RenderSettings.fog = fog;
            }
        }
    }

    internal static class LifeSizePlate
    {
        internal const string Name = "Shipwright plate preview";
        private static GameObject plate;

        internal static bool Show(Transform documents, PlateStyle style, string fontAsset, int size, string name, float scale)
        {
            Hide();
            var prefab = PlateBundle.Prefab(style);
            var source = prefab ? prefab.GetComponent<MeshFilter>() : null;
            var look = prefab ? prefab.GetComponent<MeshRenderer>() : null;
            if (!documents || !source || !source.sharedMesh || !look) return false;
            try
            {
                scale = PlateData.CleanScale(scale);
                var mesh = Mathf.Approximately(scale, 1f) || !source.sharedMesh.isReadable ? source.sharedMesh : PlateScaling.Scaled(source.sharedMesh, scale);
                Plates.TableSpot(documents, Plates.BottomOf(source.sharedMesh, scale), out Vector3 position, out Quaternion rotation);
                plate = new GameObject(Name) { layer = prefab.layer };
                plate.transform.SetPositionAndRotation(position, rotation);
                if (FloatingOriginManager.instance) plate.transform.SetParent(FloatingOriginManager.instance.transform, true);
                plate.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = plate.AddComponent<MeshRenderer>();
                renderer.shadowCastingMode = look.shadowCastingMode;
                renderer.receiveShadows = look.receiveShadows;
                var materials = look.sharedMaterials;
                if (style.FaceSlot < materials.Length) materials = PlateFaces.Dress(style, materials, fontAsset, size, name);
                renderer.sharedMaterials = materials;
                return true;
            }
            catch (Exception e)
            {
                Log.Error("Plates: the size preview failed: " + e);
                Hide();
                return false;
            }
        }

        internal static void Hide()
        {
            if (plate) Object.Destroy(plate);
            plate = null;
        }
    }

    internal sealed partial class Board
    {
        private int plateStyle;
        private string plateFont;
        private int plateSize;
        private int plateScale;
        private PlatePageParts platePage;

        private sealed class PlatePageParts
        {
            internal int Index;
            internal Renderer Picture;
            internal TextMesh Size, Scale, Metres, Price;
            internal readonly List<KeyValuePair<string, MeshRenderer>> FontButtons = new List<KeyValuePair<string, MeshRenderer>>();
            internal readonly List<Material> FontMaterials = new List<Material>();
        }

        private const float SelectorScale = 0.75f;
        private const float SelectorX = -0.155f, ArrowStep = 0.125f;

        internal const string PreviewReminder = "Click the documents\nto go back to the\nname plate page.";
        private bool previewing;
        private float nextReminder;
        private readonly List<GameObject> putAside = new List<GameObject>();

        internal static bool Previewing => IsOpen && Instance.previewing;

        private void ShowStyles(int index)
        {
            if (!PlateBundle.Loaded) { Notify.Show("Name plates are\nnot available."); return; }
            plateStyle = Math.Max(0, Array.FindIndex(PlateData.Styles, s => s.Region == yard.region));
            plateFont = PlateData.Fonts[0].Asset;
            plateSize = PlateData.DefaultSize;
            plateScale = PlateData.DefaultScaleStep;
            ShowPlate(index);
        }

        private void ShowPlate(int index)
        {
            if (Ships.Find(index) == null) { ShowShips(-1); return; }
            PlateList(index);
            PlatePage(index);
        }

        private void PlateList(int index)
        {
            items.Clear();
            var sold = PlateRegions.SoldAt(yard);
            if (!sold.Contains(plateStyle)) plateStyle = sold.Count > 0 ? sold[0] : 0;
            foreach (int style in sold)
                items.Add(new BoardItem { Text = PlateData.Styles[style].Title, Clicked = () => PickStyle(index, style) });
            ShowList(BoardList.Styles, sold.IndexOf(plateStyle), false, "back", () => ShowShips(index));
        }

        private void PickStyle(int index, int style)
        {
            if (style == plateStyle) return;
            plateStyle = style;
            if (Ships.Find(index) == null) { ShowShips(-1); return; }
            PlateList(index);
            UpdatePlatePage();
        }

        private void PlatePage(int index)
        {
            BeginPage(() => ShowPlate(index));
            var shown = platePage = new PlatePageParts { Index = index };
            page.Title(Ships.NameOf(index) + " name plate", false);

            for (int i = 0; i < PlateData.Fonts.Length; i++) FontButton(i, PlateData.Fonts[i], shown);

            shown.Picture = page.Picture(new Vector3(-0.275f, 0.43f, 0.65f), new Vector3(0.95f, 0.6175f, 0.92743f));

            var labelScale = BoardPage.PriceLabelScale * SelectorScale;
            var valueScale = new Vector3(0.01248f, 0.01248f, 0.0104f) * SelectorScale;
            page.Text(parts.PriceLabel, "Font size", new Vector3(SelectorX, 0.085f, 0.6488f), labelScale, BoardPage.AnchorMiddleCenter, BoardPage.AlignCenter);
            shown.Size = page.Text(parts.Value, "", new Vector3(SelectorX, 0.02f, 0.648f), valueScale, BoardPage.AnchorMiddleCenter, BoardPage.AlignCenter);
            page.Arrow(parts.Previous, new Vector3(SelectorX + ArrowStep, 0.02f, 0.645f), () => StepPlateSize(-1), SelectorScale);
            page.Arrow(parts.Next, new Vector3(SelectorX - ArrowStep, 0.02f, 0.645f), () => StepPlateSize(1), SelectorScale);
            page.Text(parts.PriceLabel, "Plate size", new Vector3(SelectorX, -0.05f, 0.6488f), labelScale, BoardPage.AnchorMiddleCenter, BoardPage.AlignCenter);
            shown.Scale = page.Text(parts.Value, "", new Vector3(SelectorX, -0.115f, 0.648f), valueScale, BoardPage.AnchorMiddleCenter, BoardPage.AlignCenter);
            page.Arrow(parts.Previous, new Vector3(SelectorX + ArrowStep, -0.115f, 0.645f), () => StepPlateScale(-1), SelectorScale);
            page.Arrow(parts.Next, new Vector3(SelectorX - ArrowStep, -0.115f, 0.645f), () => StepPlateScale(1), SelectorScale);
            var preview = page.Button("Preview size", new Vector3(-0.555f, 0.02f - 0.029f, 0.639f), new Vector3(0.58f, 0.58f, 1f), StartPreview);
            var previewLabel = preview.transform.parent.Find("text");
            if (previewLabel) previewLabel.localScale = new Vector3(previewLabel.localScale.x * 0.72f, previewLabel.localScale.y * 0.72f, previewLabel.localScale.z);
            shown.Metres = page.Small("", -0.36f, -0.115f);

            page.Line(0, "Hang it on any wall.");
            page.Line(1, "A renamed ship");
            page.Line(2, "needs a new plate.");
            shown.Price = page.Fee("Price:", "", Money.Names[yard.region]);
            page.MainButton("Buy", () =>
            {
                if (!PlateRegions.SoldAt(yard).Contains(plateStyle)) { ShowPlate(index); return; }
                if (Plates.Buy(yard, PlateData.Styles[plateStyle], plateFont, ShownPlateSize(index), PlateData.Scales[plateScale], index)) ShowShips(index);
            });
            UpdatePlatePage();
        }

        private int ShownPlateSize(int index) => ShownPlateSize(index, out _);

        private int ShownPlateSize(int index, out int fits)
        {
            fits = PlateFaces.MaxFittingSize(PlateData.Styles[plateStyle], plateFont, Ships.NameOf(index));
            return Math.Max(PlateData.MinSize, Math.Min(plateSize, fits));
        }

        private void UpdatePlatePage()
        {
            var shown = platePage;
            if (shown == null || !shown.Size || !shown.Metres || !shown.Picture)
            {
                if (rebuildingPlatePage) return;
                rebuildingPlatePage = true;
                try { Refresh(); }
                finally { rebuildingPlatePage = false; }
                return;
            }
            int size = ShownPlateSize(shown.Index);
            shown.Size.text = size.ToString();
            shown.Scale.text = PlateData.ScaleText(PlateData.Scales[plateScale]);
            var font = shown.Metres.font;
            shown.Metres.text = PlateData.SizeText(PlateData.Styles[plateStyle], PlateData.Scales[plateScale], font && !font.HasCharacter('×') ? " x " : " × ");
            int currency = Mathf.Clamp(yard.region, 0, Fees.PlatePrice.Length - 1);
            shown.Price.text = Money.Amount(Fees.PlatePriceAt(currency, PlateData.Scales[plateScale]));
            for (int i = 0; i < shown.FontButtons.Count; i++)
                if (shown.FontButtons[i].Value) shown.FontButtons[i].Value.sharedMaterial = shown.FontButtons[i].Key == plateFont ? parts.Medium : shown.FontMaterials[i];
            PlatePreview.Show(shown.Picture, PlateData.Styles[plateStyle], plateFont, size, Ships.NameOf(shown.Index));
        }

        private void StepPlateSize(int step)
        {
            var shown = platePage;
            if (shown == null) return;
            int size = ShownPlateSize(shown.Index, out int fits) + step;
            if (size < PlateData.MinSize || size > Math.Min(PlateData.MaxSize, fits)) return;
            plateSize = size;
            if (UISoundPlayer.instance) UISoundPlayer.instance.PlayParchmentSound();
            UpdatePlatePage();
        }

        private void StepPlateScale(int step)
        {
            int next = plateScale + step;
            if (next < 0 || next >= PlateData.Scales.Length) return;
            plateScale = next;
            if (UISoundPlayer.instance) UISoundPlayer.instance.PlayParchmentSound();
            UpdatePlatePage();
        }

        private void StartPreview()
        {
            var shown = platePage;
            if (previewing || shown == null || !documents) return;
            if (!LifeSizePlate.Show(documents, PlateData.Styles[plateStyle], plateFont, ShownPlateSize(shown.Index), Ships.NameOf(shown.Index), PlateData.Scales[plateScale]))
            {
                Notify.Show("The preview is\nnot available.");
                return;
            }
            previewing = true;
            foreach (Transform part in transform)
            {
                if (!part.gameObject.activeSelf) continue;
                putAside.Add(part.gameObject);
                part.gameObject.SetActive(false);
            }
            MouseLook.ToggleMouseLookAndCursor(true);
            if (UISoundPlayer.instance) UISoundPlayer.instance.PlayCloseSound();
            nextReminder = 0f;
            KeepReminder();
        }

        private void KeepReminder()
        {
            if (!previewing || Time.unscaledTime < nextReminder) return;
            nextReminder = Time.unscaledTime + 0.5f;
            Notify.Show(PreviewReminder, 1f);
        }

        private void EndPreview(bool boardStays)
        {
            if (!previewing) return;
            previewing = false;
            LifeSizePlate.Hide();
            foreach (var part in putAside) if (part) part.SetActive(true);
            putAside.Clear();
            Notify.Show(PreviewReminder, 0.001f);
            if (boardStays) MouseLook.ToggleMouseLookAndCursor(false);
        }

        internal static bool ResumeFromPreview(GoPointerButton clicked)
        {
            if (!Previewing || !clicked || clicked.transform != Instance.documents) return false;
            Instance.EndPreview(true);
            if (UISoundPlayer.instance) UISoundPlayer.instance.PlayOpenSound();
            Instance.UpdatePlatePage();
            return true;
        }

        private void FontButton(int i, PlateFont font, PlatePageParts shown)
        {
            var button = page.Button(font.Button, new Vector3(0.455f, 0.58f - 0.176f * i, 0.639f), new Vector3(0.58f, 0.58f, 1f), () =>
            {
                if (plateFont == font.Asset) return;
                plateFont = font.Asset;
                UpdatePlatePage();
            });
            var label = button.transform.parent.Find("text");
            var mesh = label ? label.GetComponent<TextMesh>() : null;
            var asset = Fonts.Find(font.Asset);
            if (mesh && asset)
            {
                mesh.font = asset;
                label.GetComponent<MeshRenderer>().sharedMaterial = asset.material;
            }
            if (label)
            {
                float k = font.LabelScale * 0.72f;
                label.localScale = new Vector3(label.localScale.x * k, label.localScale.y * k, label.localScale.z);
            }
            var plate = button.GetComponent<MeshRenderer>();
            shown.FontButtons.Add(new KeyValuePair<string, MeshRenderer>(font.Asset, plate));
            shown.FontMaterials.Add(plate ? plate.sharedMaterial : null);
        }
    }
}
