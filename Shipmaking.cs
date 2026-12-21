using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Formatters.Binary;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ShipwrightAndTransport
{

    internal static class Orders
    {
        internal static readonly string[] Goods = { "logs", "lumber", "nails", "wool", "copper", "iron" };

        internal struct Bill
        {
            internal int[] Amounts;
            internal int Hours;
            internal int Total { get { int total = 0; foreach (int a in Amounts) total += a; return total; } }
        }

        internal static Bill BillFor(int hull)
        {
            switch (hull)
            {
                case 10: case 90: return new Bill { Amounts = new[] { 1, 1, 2, 1, 1, 0 }, Hours = 72 };
                case 40: return new Bill { Amounts = new[] { 1, 2, 3, 1, 1, 0 }, Hours = 84 };
                case 20: case 80: return new Bill { Amounts = new[] { 2, 4, 5, 2, 2, 1 }, Hours = 168 };
                case 50: return new Bill { Amounts = new[] { 3, 5, 6, 2, 2, 2 }, Hours = 240 };
                case 30: return new Bill { Amounts = new[] { 3, 6, 8, 3, 3, 2 }, Hours = 312 };
                case 70: return new Bill { Amounts = new[] { 3, 7, 10, 4, 4, 2 }, Hours = 360 };
                default: return new Bill { Amounts = new int[6], Hours = 0 };
            }
        }

        internal static OrderRecord OrderAt(string shipyard) => State.Save.orders.Find(o => o.shipyard == shipyard);

        internal static int Price(int hull)
        {
            var template = CopyEngine.Template(hull);
            if (template != null) return template.Price;
            var original = Ships.OriginalBoat(hull);
            return original ? original.price : 0;
        }

        internal static int Missing(OrderRecord order)
        {
            var bill = BillFor(order.hull);
            int missing = 0;
            for (int i = 0; i < 6; i++) missing += Math.Max(0, bill.Amounts[i] - order.delivered[i]);
            return missing;
        }

        internal static bool Building(OrderRecord order) => order.readyHour >= 0;

        internal static bool Instant => Plugin.InstantShips != null && Plugin.InstantShips.Value;

        internal static double ReadyHour(double readyHour, double now, bool instant) => instant && (readyHour < 0 || readyHour > now) ? now : readyHour;

        internal static string RefusalToOrder(ShipyardInfo info, int hull)
        {
            if (OrderAt(info.Name) != null) return "One order at a time.";
            if (CopyEngine.Template(hull) == null) return "This ship can't be\nbuilt right now.";
            if (!CopyNumberLeft(State.Save.nextCopy, State.Save.orders.Count, SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentObjects() : null)) return "The shipyards can't build\nany more ships.";
            return null;
        }

        internal static bool CopyNumberLeft(int nextCopy, int openOrders, SaveableObject[] objects) => CopyEngine.NumbersLeft(nextCopy, objects) > openOrders;

        internal static bool Place(Shipyard yard, ShipyardInfo info, int hull, string typed, out int built)
        {
            built = -1;
            string refusal = RefusalToOrder(info, hull);
            if (refusal != null) { Notify.Show(refusal); return false; }
            int currency = yard.region;
            int fee = Fees.BuildingFee(Price(hull), Money.Rate(currency));
            if (!Money.Pay(currency, fee)) return false;
            var order = new OrderRecord
            {
                shipyard = info.Name, hull = hull, typed = ShipNames.Clean(typed), orderedDay = GameClock.Day, feePaid = fee, currency = currency,
            };
            State.Save.orders.Add(order);
            Log.Info("Ordered a " + ShipTypes.Name(hull, null) + " at " + info.Name + " for " + fee + " " + Money.Short[currency] + (Instant ? ", built at once (Instant ships)." : "."));
            if (Instant)
            {
                order.readyHour = GameClock.Hours;
                built = Complete(order);
            }
            DropAreas.Refresh();
            return true;
        }

        internal static void Cancel(ShipyardInfo info)
        {
            var order = OrderAt(info.Name);
            if (order == null) return;
            State.Save.orders.Remove(order);
            Log.Info("Cancelled the order at " + info.Name + ".");
            DropAreas.Refresh();
        }

        private static readonly OnceEach taken = new OnceEach();

        internal static void Offer(string shipyard, Good good)
        {
            if (!good || State.Off) return;
            var item = good.GetComponent<ShipItem>();
            if (!item || !item.sold || item.GetCurrentInventorySlot() >= 0 || taken.Seen(item.gameObject.GetInstanceID())) return;
            var order = OrderAt(shipyard);
            if (order == null) { Notify.Show("No order at this shipyard."); return; }
            if (good.GetAssignedMission() != null) { Notify.Show("That is mission cargo."); return; }
            var save = item.GetComponent<SaveablePrefab>();
            if (save && Compat.EconomyOverhaul.IsFinanced(save.instanceId)) { Notify.Show("That is financed cargo."); return; }
            int kind = Array.IndexOf(Goods, item.name);
            var bill = BillFor(order.hull);
            if (Building(order) || kind < 0 || order.delivered[kind] >= bill.Amounts[kind]) { Notify.Show("Not needed for this ship."); return; }
            order.delivered[kind]++;
            taken.Add(item.gameObject.GetInstanceID());
            item.DestroyItem();
            if (Missing(order) > 0)
            {
                Notify.Show("Delivered " + Goods[kind] + "\n( " + order.delivered[kind] + " / " + bill.Amounts[kind] + " )");
                return;
            }
            order.readyHour = GameClock.Hours + bill.Hours;
            Notify.Show("All materials delivered.\nReady in " + Fees.Remaining(bill.Hours) + ".", 5f);
            Log.Info("All materials delivered at " + shipyard + "; ready on day " + GameClock.DayOf(order.readyHour) + ".");
        }

        private static float nextCheck;

        internal static void Tick(bool now = false)
        {
            if (State.Off || (!now && Time.time < nextCheck)) return;
            nextCheck = Time.time + 2f;
            if (!Sun.sun) return;
            double hours = GameClock.Hours;
            if (State.Save.orders.Count == 0) return;
            bool instant = Instant;
            foreach (var order in State.Save.orders.ToArray())
            {
                order.readyHour = ReadyHour(order.readyHour, hours, instant);
                if (Building(order) && hours >= order.readyHour) Complete(order);
            }
        }

        private static int Complete(OrderRecord order)
        {
            var copy = CopyEngine.NewRecord(order.hull);
            if (copy == null) { Log.Error("Orders: no copy number is left; the order at " + order.shipyard + " waits."); return -1; }
            string type = ShipTypes.Name(order.hull, null);
            copy.number = ShipNames.NextNumber(State.Save, type);
            int index = CopyEngine.IndexOf(copy.k);
            if (!string.IsNullOrEmpty(order.typed)) ShipNames.SetTyped(State.Save, index, order.typed);
            var template = CopyEngine.Template(order.hull);
            State.Save.stored.Add(new StoredShip
            {
                saveIndex = index, shipyard = order.shipyard, slot = -1, dayStored = GameClock.DayOf(order.readyHour),
                lengthM = template != null ? template.Length : 10f, feeUnits = Fees.DailyUnits(Price(order.hull)),
            });
            State.Save.orders.Remove(order);
            DropAreas.Refresh();
            string name = Ships.NameOf(index);
            Log.Info(name + " (copy " + copy.k + ") is ready in " + order.shipyard + ".");
            Notify.Show(name + " is ready in\n" + order.shipyard + " shipyard.", 5f);
            return index;
        }
    }

    internal sealed class OnceEach
    {
        private readonly HashSet<int> seen = new HashSet<int>();

        internal bool Seen(int key) => seen.Contains(key);

        internal void Add(int key) => seen.Add(key);
    }

    internal sealed partial class Board
    {
        private static readonly Dictionary<string, string> pendingNames = new Dictionary<string, string>();
        private bool confirmCancel;

        internal void ShowOrders(int hull)
        {
            if (info.Builds.Length == 0) { ShowShips(-1); return; }
            var order = Orders.OrderAt(info.Name);
            if (hull < 0) hull = order != null ? order.hull : info.Builds[0];
            items.Clear();
            foreach (int h in info.Builds)
            {
                int each = h;
                string type = ShipTypes.Name(h, null);
                items.Add(new BoardItem { Text = order != null && order.hull == h ? type + Separator + "ordered" : type, Clicked = () => { confirmCancel = false; ShowOrders(each); } });
            }
            SetTabs(BoardTab.Order);
            ShowList(BoardList.Hulls, Array.IndexOf(info.Builds, hull), false, "close", () => Close());
            if (order != null && order.hull == hull) OrderStatusPage(order);
            else OrderPage(hull, order);
        }

        private static string BuildTime(int hours)
        {
            double days = hours / 24.0;
            return days == Math.Floor(days) ? Days((int)days) : days.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " days";
        }

        private void OrderPage(int hull, OrderRecord existing)
        {
            string type = ShipTypes.Name(hull, null);
            string key = info.Name + "/" + hull;
            BeginPage(() => ShowOrders(hull));
            NameTitle(() => pendingNames.TryGetValue(key, out var typed) && typed.Length > 0 ? typed : ShipNames.Default(type, ShipNames.PeekNumber(State.Save, type)),
                () => pendingNames.TryGetValue(key, out var typed) ? typed : "",
                name => pendingNames[key] = name);
            var bill = Orders.BillFor(hull);
            if (Orders.Instant)
            {
                page.Block(BoardPage.Left, 0.64f, "Build time:", "at once", "no materials needed");
                page.Block(BoardPage.Left, 0.36f, "When it is built:", "stored here", "see the ship list");
            }
            else
            {
                page.Block(BoardPage.Left, 0.64f, "Build time:", BuildTime(bill.Hours), "after all materials delivered");
                page.Block(BoardPage.Left, 0.36f, "Bring the goods to:", "SHIPWRIGHT sign", "on the dock");
                page.Block(BoardPage.Left, 0.08f, "When it is built:", "stored here", "see the ship list");
                Table("Materials:", bill, null);
            }
            int currency = yard.region;
            int fee = Fees.BuildingFee(Orders.Price(hull), Money.Rate(currency));
            page.Fee("Building fee:", Money.Amount(fee), Money.Names[currency] + ", paid now");
            if (Orders.Instant)
            {
                page.Small("Instant ships is on:", BoardPage.Left, -0.33f);
                page.Small("no goods, no waiting.", BoardPage.Left, -0.405f);
            }
            else
            {
                page.Small("One order at a time.", BoardPage.Left, -0.33f);
                page.Small("A cancelled order refunds", BoardPage.Left, -0.405f);
                page.Small("neither coins nor goods.", BoardPage.Left, -0.48f);
            }
            page.MainButton("Order", () =>
            {
                pendingNames.TryGetValue(key, out var typed);
                if (!Orders.Place(yard, info, hull, typed, out int built)) return;
                pendingNames.Remove(key);
                if (built > 0) ShowShips(built);
                else ShowOrders(hull);
            }, (existing != null ? 1 : 0) + " / 1");
        }

        private void OrderStatusPage(OrderRecord order)
        {
            string type = ShipTypes.Name(order.hull, null);
            BeginPage(() => ShowOrders(order.hull));
            NameTitle(() => order.typed.Length > 0 ? order.typed : ShipNames.Default(type, ShipNames.PeekNumber(State.Save, type)),
                () => order.typed, name => order.typed = name);
            var bill = Orders.BillFor(order.hull);
            bool building = Orders.Building(order);
            page.Block(BoardPage.Left, 0.64f, "Ordered:", "day " + order.orderedDay, Money.Amount(order.feePaid) + " " + Money.Names[order.currency] + " paid");
            if (building)
            {
                page.Block(BoardPage.Left, 0.36f, "Status:", "building", "all materials delivered");
                page.Block(BoardPage.Left, 0.08f, "When it is built:", "stored here", "see the ship list");
            }
            else
            {
                int missing = Orders.Missing(order);
                page.Block(BoardPage.Left, 0.36f, "Status:", "waiting for goods", missing + (missing == 1 ? " good" : " goods") + " still to bring");
                page.Block(BoardPage.Left, 0.08f, "Bring the goods to:", "SHIPWRIGHT sign", "on the dock");
            }
            Table("Delivered:", bill, order.delivered);
            if (building) page.Fee("Remaining time:", Fees.Remaining(order.readyHour - GameClock.Hours), "ready on day " + GameClock.DayOf(order.readyHour));
            else page.Fee("Remaining time:", BuildTime(bill.Hours), null);
            page.Small("Cancelling refunds", BoardPage.Left, -0.33f);
            page.Small("neither coins nor goods.", BoardPage.Left, -0.405f);
            int hull = order.hull;
            BoardButton cancel = null;
            cancel = page.MainButton(confirmCancel ? "Confirm" : "Cancel order", () =>
            {
                if (!confirmCancel) { confirmCancel = true; BoardPage.Relabel(cancel, "Confirm"); return; }
                confirmCancel = false;
                Orders.Cancel(info);
                ShowOrders(hull);
            }, "1 / 1");
        }

        private void Table(string heading, Orders.Bill bill, int[] delivered)
        {
            page.Text(parts.Label, heading, new Vector3(BoardPage.Right, 0.64f, 0.648f), BoardPage.LabelScale, BoardPage.AnchorMiddleLeft, BoardPage.AlignLeft);
            int row = 0;
            for (int i = 0; i < Orders.Goods.Length; i++)
            {
                if (bill.Amounts[i] == 0) continue;
                float y = 0.54f - 0.087f * row++;
                page.Text(parts.Label, Orders.Goods[i], new Vector3(BoardPage.Right, y, 0.648f), BoardPage.LabelScale, BoardPage.AnchorMiddleLeft, BoardPage.AlignLeft);
                string amount = delivered == null ? bill.Amounts[i].ToString() : delivered[i] + " / " + bill.Amounts[i];
                page.Text(parts.Value, amount, new Vector3(BoardPage.TableAmount, y, 0.648f), BoardPage.ValueScale, BoardPage.AnchorMiddleRight, BoardPage.AlignRight);
            }
        }
    }

    internal sealed class DropArea : MonoBehaviour
    {
        internal string Shipyard;

        private void OnTriggerEnter(Collider other)
        {
            if (!other || other.CompareTag("Player") || !other.CompareTag("Good")) return;
            try { Orders.Offer(Shipyard, other.GetComponent<Good>()); }
            catch (Exception e) { Log.Error("Drop area: " + e); }
        }
    }

    internal static class DropAreas
    {
        private struct Pose
        {
            internal float X, Z, Yaw, Floor;
            internal Pose(float x, float z, float yaw, float floor) { X = x; Z = z; Yaw = yaw; Floor = floor; }
        }

        private static readonly Dictionary<string, Pose> Poses = new Dictionary<string, Pose>
        {
            { "Gold Rock City", new Pose(5.5f, 3.5f, 30f, -0.77f) },
            { "Fort Aestrin", new Pose(-5.5f, -2.5f, 23f, -0.735f) },
            { "Dragon Cliffs", new Pose(5.0f, -1.8f, 30f, -0.59f) },
            { "Kicia Bay", new Pose(5.0f, -2.5f, 21f, -0.65f) },
        };

        private static readonly Dictionary<string, GameObject> areas = new Dictionary<string, GameObject>();
        private static float nextCheck, nextLook;
        private static bool look = true;

        internal static void Look() => look = true;

        internal static void Tick()
        {
            if (Time.time < nextCheck) return;
            nextCheck = Time.time + 3f;
            if (Time.time >= nextLook) look = true;
            Check();
        }

        internal static void Refresh()
        {
            look = true;
            Check();
        }

        private static void Check()
        {
            if (areas.Count > 0)
                foreach (var name in areas.Keys.ToArray())
                    if (!areas[name] || State.Off || Orders.OrderAt(name) == null)
                    {
                        if (areas[name]) Object.Destroy(areas[name]);
                        areas.Remove(name);
                    }
            if (!look || State.Off || State.Save.orders.Count == 0) return;
            look = false;
            nextLook = Time.time + 30f;
            foreach (var yard in Shipyards.Loaded())
            {
                var info = Shipyards.InfoOf(yard);
                if (info == null || areas.ContainsKey(info.Name) || Orders.OrderAt(info.Name) == null || !Poses.ContainsKey(info.Name)) continue;
                var documents = Shipyards.Documents(yard);
                if (!documents) { look = true; continue; }
                try { areas[info.Name] = Build(info.Name, documents.transform, Poses[info.Name]); }
                catch (Exception e) { Log.Error("Drop area at " + info.Name + " failed: " + e); }
            }
        }

        private static Vector3 FloorPoint(Transform documents, Pose pose) =>
            documents.position + new Vector3(pose.X, pose.Floor, pose.Z);

        private static string PathOf(Transform t)
        {
            string path = t ? t.name : "";
            for (var p = t ? t.parent : null; p; p = p.parent) path = p.name + "/" + path;
            return path;
        }

        private static GameObject Build(string shipyard, Transform documents, Pose pose)
        {
            var root = new GameObject("Shipwright drop area " + shipyard);
            root.transform.SetParent(documents.parent, true);
            root.transform.position = FloorPoint(documents, pose);
            Vector3 toDocuments = documents.position - root.transform.position;
            toDocuments.y = 0f;
            root.transform.rotation = toDocuments.sqrMagnitude > 0.01f ? Quaternion.LookRotation(toDocuments) : Quaternion.Euler(0f, pose.Yaw, 0f);

            var trigger = new GameObject("trigger");
            trigger.transform.SetParent(root.transform, false);
            trigger.transform.localRotation = Quaternion.Inverse(root.transform.rotation) * Quaternion.Euler(0f, pose.Yaw, 0f);
            var box = trigger.AddComponent<BoxCollider>();
            box.isTrigger = true;
            box.size = new Vector3(2.5f, 1.6f, 2.5f);
            box.center = new Vector3(0f, 0.8f, 0f);
            var body = trigger.AddComponent<Rigidbody>();
            body.isKinematic = true;
            body.useGravity = false;
            trigger.AddComponent<DropArea>().Shipyard = shipyard;

            Sign.Build(root.transform);
            Vector3 offset = root.transform.position - documents.position;
            Log.Info("Drop area built at " + shipyard + ": " + offset.ToString("F2") + " from the documents '" + PathOf(documents) + "' (active " +
                documents.gameObject.activeInHierarchy + "); parent '" + PathOf(root.transform.parent) + "', active " + root.activeInHierarchy + ".");
            return root;
        }
    }

    internal static class Sign
    {
        private static Texture2D paint;

        internal static void Build(Transform parent)
        {
            var sign = new GameObject("Shipwright sign");
            sign.transform.SetParent(parent, false);
            Box(sign.transform, "post", new Vector3(0.09f, 1.3f, 0.09f), new Vector3(0f, 0.65f, 0f), Colour(0x5f4129));
            Box(sign.transform, "board", new Vector3(0.8f, 0.44f, 0.045f), new Vector3(0f, 1.12f, 0.07f), Colour(0xa97c50));
            var face = GameObject.CreatePrimitive(PrimitiveType.Quad);
            face.name = "painted";
            Object.Destroy(face.GetComponent<Collider>());
            face.transform.SetParent(sign.transform, false);
            face.transform.localPosition = new Vector3(0f, 1.12f, 0.0935f);
            face.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            face.transform.localScale = new Vector3(0.76f, 0.42f, 1f);
            var renderer = face.GetComponent<Renderer>();
            renderer.sharedMaterial = Shared(renderer, "painted", m => m.mainTexture = Paint());
        }

        private static void Box(Transform parent, string name, Vector3 size, Vector3 position, Color colour)
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = name;
            Object.Destroy(cube.GetComponent<Collider>());
            cube.transform.SetParent(parent, false);
            cube.transform.localPosition = position;
            cube.transform.localScale = size;
            var renderer = cube.GetComponent<Renderer>();
            renderer.sharedMaterial = Shared(renderer, name, m => m.color = colour);
        }

        private static readonly Dictionary<string, Material> materials = new Dictionary<string, Material>();

        private static Material Shared(Renderer renderer, string part, Action<Material> dress)
        {
            if (materials.TryGetValue(part, out var material) && material) return material;
            material = new Material(renderer.sharedMaterial) { name = "Shipwright sign " + part };
            dress(material);
            material.SetFloat("_Glossiness", 0f);
            material.SetFloat("_Metallic", 0f);
            material.SetFloat("_SpecularHighlights", 0f);
            material.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
            material.SetFloat("_GlossyReflections", 0f);
            material.EnableKeyword("_GLOSSYREFLECTIONS_OFF");
            materials[part] = material;
            return material;
        }

        private static Texture2D Paint()
        {
            if (paint) return paint;
            const int w = 800, h = 440;
            var font = Fonts.Find("IMMORTAL");
            var ink = new float[w * h];
            bool words = TextPixels.Draw(font, "SHIPWRIGHT", 92, w, h, w / 2f, h / 2f - 73f, ink)
                && TextPixels.Draw(font, "materials here", 88, w, h, w / 2f, h / 2f + 73f, ink);
            if (!words) Log.Warn("The SHIPWRIGHT sign's font IMMORTAL was not found: the sign shows its frame only.");
            paint = new Texture2D(w, h, TextureFormat.RGBA32, true);
            var wood = (Color32)Colour(0xa97c50);
            var frame = new Color32(36, 20, 8, 230);
            var text = new Color32(28, 16, 6, 255);
            var pixels = new Color32[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int top = h - 1 - y;
                    bool onFrame = InBand(x, 26, 26 + 748) && InBand(top, 26, 26 + 388)
                        && (Math.Abs(x - 26) <= 6 || Math.Abs(x - 774) <= 6 || Math.Abs(top - 26) <= 6 || Math.Abs(top - 414) <= 6);
                    var colour = onFrame ? Color32.Lerp(wood, frame, frame.a / 255f) : wood;
                    pixels[y * w + x] = Color32.Lerp(colour, text, ink[top * w + x] * 0.95f);
                }
            paint.SetPixels32(pixels);
            paint.Apply(true);
            return paint;
        }

        private static bool InBand(int v, int from, int to) => v >= from - 6 && v <= to + 6;

        private static Color Colour(int rgb) => new Color32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
    }

    internal static class Fonts
    {
        private static readonly Dictionary<string, Font> cache = new Dictionary<string, Font>();

        internal static Font Find(string name)
        {
            if (cache.TryGetValue(name, out var font) && font) return font;
            foreach (var candidate in Resources.FindObjectsOfTypeAll<Font>())
                if (candidate && candidate.name == name) { cache[name] = candidate; return candidate; }
            return null;
        }
    }

    internal static class TextPixels
    {
        internal static bool Draw(Font font, string text, int px, int w, int h, float centreX, float centreY, float[] coverage)
        {
            if (!font || string.IsNullOrEmpty(text)) return false;
            font.RequestCharactersInTexture(text, px);
            var m = PlateFaces.Measure(font, text, px);
            var read = Render(font, text, px, w, h, centreX - m.Advance / 2f, centreY + (m.InkTop + m.InkBottom) / 2f);
            try
            {
                var pixels = read.GetPixels32();
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = (h - 1 - y) * w + x;
                        coverage[i] = Math.Max(coverage[i], pixels[y * w + x].r / 255f);
                    }
                return true;
            }
            finally { Object.Destroy(read); }
        }

        internal static Texture2D Render(Font font, string text, int px, int w, int h, float pen, float baseline)
        {
            var target = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var previous = RenderTexture.active;
            var read = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            try
            {
                RenderTexture.active = target;
                GL.Clear(true, true, Color.black);
                GL.PushMatrix();
                GL.LoadPixelMatrix(0, w, h, 0);
                font.material.SetPass(0);
                GL.Begin(GL.QUADS);
                GL.Color(Color.white);
                foreach (char c in text)
                {
                    if (!font.GetCharacterInfo(c, out CharacterInfo info, px)) continue;
                    float x0 = pen + info.minX, x1 = pen + info.maxX;
                    float top = baseline - info.maxY, bottom = baseline - info.minY;
                    GL.TexCoord(info.uvTopLeft); GL.Vertex3(x0, top, 0f);
                    GL.TexCoord(info.uvTopRight); GL.Vertex3(x1, top, 0f);
                    GL.TexCoord(info.uvBottomRight); GL.Vertex3(x1, bottom, 0f);
                    GL.TexCoord(info.uvBottomLeft); GL.Vertex3(x0, bottom, 0f);
                    pen += info.advance;
                }
                GL.End();
                GL.PopMatrix();
                read.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                return read;
            }
            catch { Object.Destroy(read); throw; }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
            }
        }
    }

    internal sealed class HullTemplate
    {
        internal int Hull;
        internal GameObject Root;
        internal string Name;
        internal int Price;
        internal float Length;
        internal Transform WalkColsRoot;
        internal Quaternion DeckRotation;
        internal Vector3 DeckScale;
    }

    internal static class CopyEngine
    {
        internal const int FirstIndex = 1000, BlockSize = 10, MaxCopies = 103, RegistrySize = 2048;
        internal const int OtherModsFirst = 1200, OtherModsLast = 1399;
        private static readonly Dictionary<int, SaveableObject[]> parts = new Dictionary<int, SaveableObject[]>();
        private static readonly Dictionary<int, HullTemplate> templates = new Dictionary<int, HullTemplate>();
        private static GameObject holder;

        internal static int IndexOf(int k) => FirstIndex + BlockSize * k;

        internal static bool IsCopyIndex(int index) => index >= FirstIndex + BlockSize && index < RegistrySize && (index - FirstIndex) % BlockSize == 0;

        internal static bool InCopyBlock(int index) => index >= FirstIndex + BlockSize && index < RegistrySize;

        internal static bool ReservedBlock(int k) => IndexOf(k) <= OtherModsLast && IndexOf(k) + BlockSize - 1 >= OtherModsFirst;

        internal static int NumbersLeft(int nextCopy, SaveableObject[] objects)
        {
            int left = 0;
            for (int k = Math.Max(nextCopy, 0); k <= MaxCopies; k++) if (Free(objects, k)) left++;
            return left;
        }

        internal static HashSet<int> CopyRoots()
        {
            var roots = new HashSet<int>();
            foreach (var copy in State.Save.copies) if (copy != null) roots.Add(IndexOf(copy.k));
            return roots;
        }

        internal static bool IsOwnPart(int block, SaveableObject saveable) =>
            saveable && parts.TryGetValue(block, out var own) && Array.IndexOf(own, saveable) >= 0;

        private static void NullParts(SaveableObject[] objects, int block)
        {
            if (objects == null || !parts.TryGetValue(block, out var own)) return;
            foreach (var part in own)
                if (part && part.sceneIndex >= 0 && part.sceneIndex < objects.Length && ReferenceEquals(objects[part.sceneIndex], part))
                    objects[part.sceneIndex] = null;
        }

        private static bool Free(SaveableObject[] objects, int k) => !ReservedBlock(k) && !BlockInUse(objects, k);

        private static bool BlockInUse(SaveableObject[] objects, int k)
        {
            if (objects == null) return false;
            for (int i = IndexOf(k); i < IndexOf(k) + BlockSize && i < objects.Length; i++) if (objects[i]) return true;
            return false;
        }

        internal static CopyRecord RecordOfIndex(int index)
        {
            if (!IsCopyIndex(index)) return null;
            foreach (var copy in State.Save.copies) if (IndexOf(copy.k) == index) return copy;
            return null;
        }

        internal static bool CanSpawn(CopyRecord copy) => copy != null && templates.TryGetValue(copy.hull, out var t) && t.Root;

        internal static HullTemplate Template(int hull) => templates.TryGetValue(hull, out var t) && t.Root ? t : null;

        internal static void CaptureTemplates()
        {
            templates.Clear();
            if (holder) Object.Destroy(holder);
            holder = new GameObject("Shipwright hull templates");
            holder.SetActive(false);
            foreach (int hull in ShipTypes.VanillaHulls)
            {
                try
                {
                    var template = Capture(hull);
                    if (template != null) templates[hull] = template;
                }
                catch (Exception e) { Log.Error("Copies: capturing the template of hull " + hull + " failed: " + e); }
            }
            Log.Info("Copies: " + templates.Count + " of " + ShipTypes.VanillaHulls.Length + " hull templates captured.");
        }

        private static PurchasableBoat Original(int hull)
        {
            var registered = Ships.BoatOf(hull);
            if (registered) return registered;
            foreach (var saveable in Resources.FindObjectsOfTypeAll<SaveableObject>())
                if (saveable && saveable.sceneIndex == hull && saveable.gameObject.scene.IsValid() && saveable.GetComponent<PurchasableBoat>() && saveable.GetComponent<BoatRefs>())
                    return saveable.GetComponent<PurchasableBoat>();
            return null;
        }

        internal static Transform DeckOf(GameObject boat)
        {
            if (!boat) return null;
            var refs = boat.GetComponent<BoatRefs>();
            var embarkDecks = new List<Transform>();
            foreach (var embark in boat.GetComponentsInChildren<BoatEmbarkCollider>(true))
                if (embark && embark.walkCollider) embarkDecks.Add(embark.walkCollider);
            return DeckRule(refs && refs.walkCol ? refs.walkCol : null, embarkDecks);
        }

        internal static T DeckRule<T>(T refsDeck, IEnumerable<T> embarkDecks) where T : class
        {
            if (refsDeck != null) return refsDeck;
            T found = null;
            foreach (var deck in embarkDecks)
            {
                if (deck == null) continue;
                if (found == null) found = deck;
                else if (!found.Equals(deck)) return null;
            }
            return found;
        }

        private static HullTemplate Capture(int hull)
        {
            var live = Original(hull);
            var refs = live ? live.GetComponent<BoatRefs>() : null;
            var liveDeck = live ? DeckOf(live.gameObject) : null;
            if (!refs || !liveDeck || !refs.boatModel) { Log.Warn("Copies: hull " + hull + " was not found complete; it can't be copied."); return null; }
            Transform deck = liveDeck, deckParent = deck.parent;
            Vector3 deckPosition = deck.localPosition, deckScale = deck.localScale;
            Quaternion deckRotation = deck.localRotation;
            var mooring = live.GetComponent<BoatMooringRopes>();
            Transform anchor = mooring && mooring.anchor ? mooring.anchor.transform : null;
            Transform anchorParent = anchor ? anchor.parent : null;
            GameObject root;
            deck.SetParent(live.transform, true);
            if (anchor) anchor.SetParent(refs.boatModel, true);
            try { root = Object.Instantiate(live.gameObject, holder.transform, true); }
            finally
            {
                deck.SetParent(deckParent, false);
                deck.localPosition = deckPosition;
                deck.localRotation = deckRotation;
                deck.localScale = deckScale;
                if (anchor) anchor.SetParent(anchorParent, true);
            }
            root.SetActive(false);
            root.name = live.gameObject.name;
            var copyRefs = root.GetComponent<BoatRefs>();
            if (copyRefs && !copyRefs.walkCol)
            {
                copyRefs.walkCol = DeckOf(root);
                Log.Info("Copies: the " + root.name + " template's BoatRefs had no deck; given its own from its embark colliders (" + (copyRefs.walkCol ? copyRefs.walkCol.name : "none") + ").");
            }
            var copyMooring = root.GetComponent<BoatMooringRopes>();
            if (copyMooring) { copyMooring.mooringFront = null; copyMooring.mooringBack = null; }
            if (copyRefs && copyRefs.walkCol)
                foreach (var box in copyRefs.walkCol.GetComponentsInChildren<BoxCollider>(true))
                    if (box && box.gameObject.name == "trapdoor" && box.GetComponents<Component>().Length == 2) Object.DestroyImmediate(box.gameObject);
            Compat.ShipMods.OnTemplate(root, live.gameObject);
            return new HullTemplate
            {
                Hull = hull, Root = root, Name = live.gameObject.name, Price = live.price, Length = Storage.LengthOf(live, hull),
                WalkColsRoot = deckParent, DeckRotation = deckRotation, DeckScale = deckScale,
            };
        }

        internal static PurchasableBoat Spawn(CopyRecord copy, Vector3 position, Quaternion rotation, bool fresh = true)
        {
            var template = Template(copy.hull);
            if (template == null) { Log.Error("Copies: no template for hull " + copy.hull + "; copy " + copy.k + " can't be built."); return null; }
            int block = IndexOf(copy.k);
            GameObject go = null;
            try
            {
                go = Object.Instantiate(template.Root, Refs.shiftingWorld ? Refs.shiftingWorld : null, false);
                go.name = template.Name + "(Clone)";
                go.transform.position = position;
                go.transform.rotation = rotation;
                int spare = block + 5;
                var own = go.GetComponentsInChildren<SaveableObject>(true);
                foreach (var saveable in own)
                {
                    int offset = saveable.sceneIndex - copy.hull;
                    saveable.sceneIndex = offset >= 0 && offset < BlockSize ? block + offset : spare < block + 9 ? spare++ : block + 8;
                }
                var root = go.GetComponent<SaveableObject>();
                root.sceneIndex = block;
                root.extraSetting = true;
                OwnPaint(go);
                Compat.ShipMods.BeforeActivation(go, copy.hull);
                go.SetActive(true);
                var refs = go.GetComponent<BoatRefs>();
                if (refs && refs.walkCol) PlaceDeck(refs.walkCol, template, copy.k);
                var damage = go.GetComponent<BoatDamage>();
                if (refs && refs.walkCol && damage)
                    foreach (var pump in refs.walkCol.GetComponentsInChildren<BilgePump>(true)) pump.damage = damage;
                Register(go);
                Compat.ShipMods.AfterActivation(go, copy.hull);
                parts[block] = own;
                var boat = go.GetComponent<PurchasableBoat>();
                var purchase = GameAccess.Get<GameObject>(boat, "purchaseUI");
                if (purchase) purchase.SetActive(false);
                if (fresh) Storage.ResetJibs(boat);
                copy.spawned = true;
                Log.Info("Copies: built " + Ships.NameOf(block) + " (copy " + copy.k + ", hull " + copy.hull + ").");
                return boat;
            }
            catch (Exception e)
            {
                Log.Error("Copies: building copy " + copy.k + " failed: " + e);
                if (go) Object.Destroy(go);
                return null;
            }
        }

        private static readonly Type PaintType = typeof(SaveableObject).Assembly.GetType("BoatCustomColors");
        private static readonly FieldInfo[] PaintMaterials = PaintType == null ? new FieldInfo[0]
            : Array.FindAll(PaintType.GetFields(BindingFlags.Public | BindingFlags.Instance), f => f.FieldType == typeof(Material) && f.Name.StartsWith("painted", StringComparison.Ordinal));

        private static void OwnPaint(GameObject go)
        {
            var colors = PaintType != null ? go.GetComponent(PaintType) : null;
            if (!colors) return;
            foreach (var field in PaintMaterials)
                if (field.GetValue(colors) is Material shared && shared) field.SetValue(colors, new Material(shared));
        }

        private static void PlaceDeck(Transform deck, HullTemplate template, int k)
        {
            deck.SetParent(template.WalkColsRoot, false);
            deck.localRotation = template.DeckRotation;
            deck.localScale = template.DeckScale;
            float z = 250f + 150f * k;
            for (int attempt = 0; attempt < 40; attempt++)
            {
                deck.localPosition = new Vector3(0f, 0f, z);
                if (!Overlaps(deck)) return;
                z += 150f;
            }
            Log.Warn("Copies: no free spot found for a deck; it may overlap another.");
        }

        private static bool Overlaps(Transform deck)
        {
            if (!deck.parent) return false;
            Bounds? mine = ColliderBounds(deck);
            if (mine == null) return false;
            foreach (Transform other in deck.parent)
            {
                if (other == deck) continue;
                Bounds? theirs = ColliderBounds(other);
                if (theirs != null && theirs.Value.Intersects(mine.Value)) return true;
            }
            return false;
        }

        private static Bounds? ColliderBounds(Transform t)
        {
            Bounds? bounds = null;
            foreach (var collider in t.GetComponentsInChildren<Collider>())
            {
                if (!collider.enabled) continue;
                if (bounds == null) bounds = collider.bounds;
                else { var b = bounds.Value; b.Encapsulate(collider.bounds); bounds = b; }
            }
            return bounds;
        }

        private static void Register(GameObject go)
        {
            var switcher = Object.FindObjectOfType<BoatHorizonPerformanceSwitcher>();
            var horizon = FindHorizon(go);
            if (switcher && horizon && switcher.horizons != null && Array.IndexOf(switcher.horizons, horizon) < 0)
            {
                var horizons = new BoatHorizon[switcher.horizons.Length + 1];
                switcher.horizons.CopyTo(horizons, 0);
                horizons[horizons.Length - 1] = horizon;
                switcher.horizons = horizons;
            }
            try
            {
                var camera = BoatCamera.instance;
                var field = AccessTools.Field(typeof(BoatCamera), "splashAnimSets");
                var splash = go.transform.Find("anim splash set");
                if (camera && field != null && splash && field.GetValue(camera) is Transform[] sets && Array.IndexOf(sets, splash) < 0)
                {
                    var grown = new Transform[sets.Length + 1];
                    sets.CopyTo(grown, 0);
                    grown[grown.Length - 1] = splash;
                    field.SetValue(camera, grown);
                }
            }
            catch (Exception e) { Log.Warn("Copies: the splash set was not registered: " + e.Message); }
        }

        private static BoatHorizon FindHorizon(GameObject go)
        {
            foreach (var horizon in go.GetComponentsInChildren<BoatHorizon>(true))
                if (horizon.transform.parent == go.transform) return horizon;
            return null;
        }

        internal static void Retire(CopyRecord copy, string why = "sold")
        {
            if (copy == null) return;
            State.Save.copies.Remove(copy);
            int block = IndexOf(copy.k);
            CacheFrames.Forget(block);
            var boat = Ships.BoatOf(block);
            if (boat)
            {
                var go = boat.gameObject;
                var switcher = Object.FindObjectOfType<BoatHorizonPerformanceSwitcher>();
                var horizon = FindHorizon(go);
                if (switcher && horizon && switcher.horizons != null && Array.IndexOf(switcher.horizons, horizon) >= 0)
                    switcher.horizons = Array.FindAll(switcher.horizons, h => h != horizon);
                var refs = go.GetComponent<BoatRefs>();
                if (refs && refs.walkCol) refs.walkCol.gameObject.SetActive(false);
                var mooring = go.GetComponent<BoatMooringRopes>();
                if (mooring && mooring.anchor) mooring.anchor.gameObject.SetActive(false);
                var saveable = go.GetComponent<SaveableObject>();
                if (saveable) saveable.extraSetting = false;
                go.SetActive(false);
            }
            NullParts(SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentObjects() : null, block);
            parts.Remove(block);
            Log.Info("Copies: copy " + copy.k + " (hull " + copy.hull + ") " + why + (boat ? "; switched off where it lay, gone from the next load." : "; it was never built."));
        }

        internal static CopyRecord NewRecord(int hull)
        {
            var objects = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentObjects() : null;
            int k = State.Save.nextCopy;
            while (k <= MaxCopies && !Free(objects, k)) k++;
            if (k > MaxCopies) return null;
            State.Save.nextCopy = k + 1;
            var copy = new CopyRecord { k = k, hull = hull };
            State.Save.copies.Add(copy);
            return copy;
        }

        private static readonly FieldInfo CurrentObjects = AccessTools.Field(typeof(SaveLoadManager), "currentObjects");
        private static readonly FieldInfo CurrentPrefabs = AccessTools.Field(typeof(SaveLoadManager), "currentPrefabs");
        internal static SaveableObject[] RealObjects;
        internal static List<SaveablePrefab> RealPrefabs;
        private static Dictionary<int, int> SaveOwners;
        private static HashSet<int> SaveRoots;

        internal static int BlockOfParent(int parent, ICollection<int> roots) => roots != null && roots.Contains(parent) ? parent : 0;

        private static Dictionary<int, int> ItemOwners(SaveableObject[] objects, List<SaveablePrefab> prefabs, ICollection<int> roots)
        {
            var items = new List<CrateRule.Item>(prefabs.Count);
            foreach (var prefab in prefabs)
                if (prefab) items.Add(new CrateRule.Item(prefab.instanceId, BlockOfParent(prefab.GetParentObject(), roots), prefab.currentCrateId));
            for (int i = 0; i < objects.Length; i++)
            {
                var local = objects[i] ? objects[i].localItems : null;
                if (!local || !local.HasLocalItems()) continue;
                foreach (var data in local.GetCachedItems())
                    if (data != null) items.Add(new CrateRule.Item(data.instanceId, BlockOfParent(i, roots), data.crateId));
            }
            return CrateRule.Owners(items);
        }

        private static int OwnerOf(Dictionary<int, int> owners, SaveablePrefab prefab, ICollection<int> roots) =>
            owners.TryGetValue(prefab.instanceId, out int owner) ? owner : BlockOfParent(prefab.GetParentObject(), roots);

        internal static object[] HideFromSave()
        {
            var manager = SaveLoadManager.instance;
            if (!manager || State.Save.copies.Count == 0) return null;
            var objects = (SaveableObject[])CurrentObjects.GetValue(manager);
            var prefabs = (List<SaveablePrefab>)CurrentPrefabs.GetValue(manager);
            var roots = CopyRoots();
            var filteredObjects = (SaveableObject[])objects.Clone();
            foreach (int block in roots) NullParts(filteredObjects, block);
            var owners = ItemOwners(objects, prefabs, roots);
            LeaveForTheirCrates(prefabs, owners, roots);
            var filteredPrefabs = new List<SaveablePrefab>(prefabs.Count);
            foreach (var prefab in prefabs)
                if (!prefab || OwnerOf(owners, prefab, roots) == 0) filteredPrefabs.Add(prefab);
            RealObjects = objects;
            RealPrefabs = prefabs;
            SaveOwners = owners;
            SaveRoots = roots;
            CurrentObjects.SetValue(manager, filteredObjects);
            CurrentPrefabs.SetValue(manager, filteredPrefabs);
            return new object[] { objects, prefabs };
        }

        private static void LeaveForTheirCrates(List<SaveablePrefab> prefabs, Dictionary<int, int> owners, ICollection<int> roots)
        {
            var leaving = new List<KeyValuePair<SaveablePrefab, int>>();
            Dictionary<int, SaveablePrefab> byId = null;
            foreach (var prefab in prefabs)
            {
                if (!prefab || !roots.Contains(prefab.GetParentObject()) || OwnerOf(owners, prefab, roots) != 0) continue;
                if (byId == null)
                {
                    byId = new Dictionary<int, SaveablePrefab>();
                    foreach (var other in prefabs) if (other) byId[other.instanceId] = other;
                }
                SaveablePrefab crate = null;
                bool inWorld = prefab.currentCrateId != 0 && prefab.currentCrateId != prefab.instanceId && byId.TryGetValue(prefab.currentCrateId, out crate) && crate;
                int? parent = CrateRule.LeavingParent(prefab.GetParentObject(), 0, inWorld, inWorld ? crate.GetParentObject() : 0, roots);
                if (parent.HasValue) leaving.Add(new KeyValuePair<SaveablePrefab, int>(prefab, parent.Value));
            }
            if (leaving.Count == 0) return;
            var names = new List<string>();
            foreach (var pair in leaving)
            {
                names.Add(pair.Key.name + " (off " + Ships.NameOf(BlockOfParent(pair.Key.GetParentObject(), roots)) + ", now " + (pair.Value > 0 ? "aboard " + pair.Value : "in the world") + ")");
                GameAccess.LeaveShip(pair.Key, pair.Value);
            }
            Log.Info("Copies: " + leaving.Count + " item(s) in crates off a copy left it before the save, as at a store: " + string.Join(", ", names.ToArray()) + ".");
        }

        internal static void RestoreAfterSave(object[] state)
        {
            if (state == null) return;
            var manager = SaveLoadManager.instance;
            if (manager)
            {
                CurrentObjects.SetValue(manager, state[0]);
                CurrentPrefabs.SetValue(manager, state[1]);
            }
            RealObjects = null;
            RealPrefabs = null;
            SaveOwners = null;
            SaveRoots = null;
        }

        internal static void CaptureForSave()
        {
            var objects = RealObjects ?? (SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentObjects() : null);
            var prefabs = RealPrefabs ?? (SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentPrefabs() : null);
            if (objects == null || prefabs == null) return;
            if (WithExtraDirt == null && WithoutExtraDirt == null)
            {
                if (!stateReported) Log.Error("Copies: the game's saved ship data has changed, so no copy can be saved; each keeps its last saved state.");
                stateReported = true;
                return;
            }
            Vector3 offset = FloatingOriginManager.instance ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;
            var manager = SaveLoadManager.instance;
            object hidden = RealObjects != null && manager ? CurrentObjects.GetValue(manager) : null;
            if (hidden != null) CurrentObjects.SetValue(manager, RealObjects);
            try
            {
                var roots = RealObjects != null && SaveRoots != null ? SaveRoots : CopyRoots();
                var owners = RealObjects != null && SaveOwners != null ? SaveOwners : ItemOwners(objects, prefabs, roots);
                foreach (var copy in State.Save.copies)
                {
                    if (!copy.spawned) continue;
                    int block = IndexOf(copy.k);
                    if (block + BlockSize > objects.Length || !IsOwnPart(block, objects[block])) continue;
                    try
                    {
                        var data = new List<SaveObjectData>();
                        for (int i = block; i < block + BlockSize; i++)
                            if (IsOwnPart(block, objects[i])) data.Add(ObjectData(objects[i], offset));
                        var items = new List<SavePrefabData>();
                        int inCrates = 0;
                        foreach (var prefab in prefabs)
                        {
                            if (!prefab || OwnerOf(owners, prefab, roots) != block) continue;
                            items.Add(prefab.PrepareSaveData());
                            if (BlockOfParent(prefab.GetParentObject(), roots) != block) inCrates++;
                        }
                        if (inCrates > 0) Log.Debug("Copies: copy " + copy.k + " keeps " + inCrates + " items in its crates that aren't counted aboard it.");
                        var local = objects[block].localItems;
                        if (local && local.HasLocalItems()) items.AddRange(local.GetCachedItems());
                        copy.objects = Encode(data.ToArray());
                        copy.items = Encode(items.ToArray());
                    }
                    catch (Exception e) { Log.Error("Copies: saving copy " + copy.k + " failed (its last saved state stays): " + e); }
                }
            }
            finally { if (hidden != null) CurrentObjects.SetValue(manager, hidden); }
        }

        private static readonly Type[] SavedState =
            { typeof(Vector3), typeof(Quaternion), typeof(Quaternion), typeof(int), typeof(bool), typeof(float), typeof(float), typeof(float), typeof(byte[]) };
        private static readonly ConstructorInfo WithExtraDirt = StateConstructor(typeof(SaveObjectData), typeof(byte[][]), typeof(SaveBoatCustomizationData));
        private static readonly ConstructorInfo WithoutExtraDirt = StateConstructor(typeof(SaveObjectData), typeof(SaveBoatCustomizationData));
        private static bool stateReported;

        internal static ConstructorInfo StateConstructor(Type type, params Type[] last) => type.GetConstructor(SavedState.Concat(last).ToArray());

        private static readonly FieldInfo ExtraDirt = typeof(SaveableObject).GetField("extraTextures");

        private static SaveObjectData ObjectData(SaveableObject saveable, Vector3 offset)
        {
            byte[] texture = saveable.extraTexture ? saveable.extraTexture.EncodeToPNG() : null;
            byte[][] extraDirt = null;
            if (ExtraDirt != null && ExtraDirt.GetValue(saveable) is Texture2D[] extra)
            {
                extraDirt = new byte[extra.Length][];
                for (int i = 0; i < extra.Length; i++)
                    if (extra[i]) extraDirt[i] = extra[i].EncodeToPNG();
            }
            SaveBoatCustomizationData customization = saveable.customization ? saveable.customization.GetData() : null;
            Quaternion sinkRotation = default(Quaternion);
            if (saveable.damage)
            {
                saveable.extraValue = saveable.damage.waterLevel;
                saveable.extraValue1 = saveable.damage.hullDamage;
                saveable.extraValue2 = saveable.damage.oakum;
                sinkRotation = saveable.damage.GetSinkRotation();
            }
            if (saveable.anchor)
            {
                saveable.extraSetting = saveable.anchor.IsSet();
                saveable.extraValue = saveable.anchor.GetRopeLength();
            }
            return WithExtraDirt != null
                ? (SaveObjectData)WithExtraDirt.Invoke(new object[] { saveable.transform.position - offset, saveable.transform.rotation, sinkRotation, saveable.sceneIndex, saveable.extraSetting,
                    saveable.extraValue, saveable.extraValue1, saveable.extraValue2, texture, extraDirt, customization })
                : (SaveObjectData)WithoutExtraDirt.Invoke(new object[] { saveable.transform.position - offset, saveable.transform.rotation, sinkRotation, saveable.sceneIndex, saveable.extraSetting,
                    saveable.extraValue, saveable.extraValue1, saveable.extraValue2, texture, customization });
        }

        private static string Encode(object value)
        {
            using (var stream = new MemoryStream())
            {
                new BinaryFormatter().Serialize(stream, value);
                return Convert.ToBase64String(stream.ToArray());
            }
        }

        private static T Decode<T>(string text) where T : class
        {
            if (string.IsNullOrEmpty(text)) return null;
            using (var stream = new MemoryStream(Convert.FromBase64String(text)))
                return new BinaryFormatter().Deserialize(stream) as T;
        }

        internal static void RestoreAll()
        {
            foreach (var copy in State.Save.copies)
            {
                if (!copy.spawned) continue;
                copy.spawned = false;
                try
                {
                    var data = Decode<SaveObjectData[]>(copy.objects);
                    var items = Decode<SavePrefabData[]>(copy.items);
                    int block = IndexOf(copy.k);
                    SaveObjectData main = null;
                    if (data != null) foreach (var d in data) if (d.sceneIndex == block) main = d;
                    if (main == null) { BackToStorage(copy); continue; }
                    Vector3 offset = FloatingOriginManager.instance ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;
                    var boat = Spawn(copy, (Vector3)main.position + offset, main.rotation, false);
                    if (!boat) { copy.spawned = true; continue; }
                    Plugin.Instance.StartCoroutine(LoadAfterStart(copy, boat, data, items));
                }
                catch (Exception e)
                {
                    copy.spawned = true;
                    Log.Error("Copies: restoring copy " + copy.k + " failed (its saved state is kept): " + e);
                }
            }
        }

        private static void BackToStorage(CopyRecord copy)
        {
            int index = IndexOf(copy.k);
            copy.objects = "";
            copy.items = "";
            CacheFrames.Forget(index);
            var record = Storage.RecordOf(index);
            if (record == null)
            {
                var template = Template(copy.hull);
                record = new StoredShip
                {
                    saveIndex = index, shipyard = BuildingYard(copy.hull), dayStored = GameClock.Day,
                    lengthM = template != null ? template.Length : 10f, feeUnits = Fees.DailyUnits(Orders.Price(copy.hull)),
                };
                State.Save.stored.Add(record);
            }
            record.slot = -1;
            record.cargoUnits = 0;
            record.massLb = record.cargoLb = 0f;
            Log.Warn("Copies: " + Ships.NameOf(index) + " (copy " + copy.k + ") has no saved state; it is stored at " + record.shipyard + " as a new ship of its hull, built at its next take-out.");
        }

        internal static string BuildingYard(int hull)
        {
            foreach (var info in Shipyards.Table)
                if (Array.IndexOf(info.Builds, hull) >= 0) return info.Name;
            return Shipyards.Table[0].Name;
        }

        private static IEnumerator LoadAfterStart(CopyRecord copy, PurchasableBoat boat, SaveObjectData[] data, SavePrefabData[] items)
        {
            yield return null;
            if (!boat) { Log.Error("Copies: copy " + copy.k + " was gone before its state was loaded."); yield break; }
            foreach (var d in data)
            {
                var target = SaveLoadManager.instance.GetObject(d.sceneIndex);
                if (!target) continue;
                try { target.Load(d); }
                catch (Exception e) { Log.Error("Copies: loading " + target.name + " (" + d.sceneIndex + ") of copy " + copy.k + " failed: " + e); }
            }
            var local = boat.GetComponent<BoatLocalItems>();
            if (items != null && local)
                foreach (var item in items) local.AddCachedItemFromSaveData(item);
            Compat.EconomyOverhaul.HandBackIfSeized(boat);
        }
    }

    internal static class CrateRule
    {
        internal struct Item
        {
            internal int Id, Owner, Crate;

            internal Item(int id, int owner, int crate) { Id = id; Owner = owner; Crate = crate; }
        }

        internal static Dictionary<int, int> Owners(IList<Item> items)
        {
            var byParent = new Dictionary<int, int>();
            foreach (var item in items) byParent[item.Id] = item.Owner;
            var owners = new Dictionary<int, int>();
            foreach (var item in items)
                owners[item.Id] = item.Crate != 0 && item.Crate != item.Id && byParent.TryGetValue(item.Crate, out int crate) ? crate : item.Owner;
            return owners;
        }

        internal static bool InCrate(Item item, ICollection<int> crates) => item.Crate != 0 && item.Crate != item.Id && crates.Contains(item.Crate);

        internal static HashSet<int> FilledCrates(ICollection<int> hers, IEnumerable<Item> items)
        {
            var filled = new HashSet<int>();
            foreach (var item in items) if (InCrate(item, hers)) filled.Add(item.Crate);
            return filled;
        }

        internal static int? LeavingParent(int parent, int owner, bool crateInWorld, int crateParent, ICollection<int> roots) =>
            owner != 0 || !roots.Contains(parent) ? (int?)null
            : crateInWorld && crateParent > 0 && !roots.Contains(crateParent) ? crateParent : -1;
    }

    [HarmonyPatch(typeof(SaveLoadManager), "Awake")]
    internal static class RegistrySizePatch
    {
        private static readonly FieldInfo Objects = AccessTools.Field(typeof(SaveLoadManager), "currentObjects");

        private static void Postfix(SaveLoadManager __instance)
        {
            var objects = (SaveableObject[])Objects.GetValue(__instance);
            if (objects == null || objects.Length >= CopyEngine.RegistrySize) return;
            var grown = new SaveableObject[CopyEngine.RegistrySize];
            objects.CopyTo(grown, 0);
            Objects.SetValue(__instance, grown);
        }
    }

    [HarmonyPatch]
    internal static class SaveFilterPatch
    {
        private static MethodBase TargetMethod() => AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(SaveLoadManager), "DoSaveGame"));

        private static readonly AccessTools.FieldRef<SaveLoadManager, bool> Busy = BusyField();

        private static AccessTools.FieldRef<SaveLoadManager, bool> BusyField()
        {
            try { return AccessTools.FieldRefAccess<SaveLoadManager, bool>("busy"); }
            catch (Exception e) { Log.Warn("Copies: SaveLoadManager.busy not found (" + e.Message + "); copies are hidden on every step of a save."); return null; }
        }

        internal static bool Writes(bool? busy) => busy != false;

        private static void Prefix(out object[] __state)
        {
            __state = null;
            try
            {
                var manager = SaveLoadManager.instance;
                if (Writes(Busy != null && manager ? Busy(manager) : (bool?)null)) __state = CopyEngine.HideFromSave();
            }
            catch (Exception e) { Log.Error("Copies: hiding copies from the save failed: " + e); }
        }

        private static void Finalizer(object[] __state)
        {
            try { CopyEngine.RestoreAfterSave(__state); }
            catch (Exception e) { Log.Error("Copies: restoring the registry after the save failed: " + e); }
        }
    }
}

namespace ShipwrightAndTransport.Compat
{

    internal static class ShipMods
    {
        private static readonly Dictionary<int, string> DavitHulls = new Dictionary<int, string>
        {
            { 50, "brig" }, { 20, "sanbuq" }, { 80, "junk" }, { 70, "jong" },
        };

        internal static void OnTemplate(GameObject template, GameObject original)
        {
            StripTowingSets(template);
            StripClipMaskTrigger(template);
            StripFishermansStays(template, original);
        }

        internal static void BeforeActivation(GameObject copy, int hull)
        {
            if (DavitHulls.TryGetValue(hull, out string name)) AddDavits(copy, name);
        }

        internal static void AfterActivation(GameObject copy, int hull)
        {
            RegisterWithShipyardExpansion(copy, hull);
        }

        private static bool noDavits;

        private static void AddDavits(GameObject copy, string name)
        {
            var type = Mods.TypeNamed("Dinghies.DinghiesPatches");
            if (type == null) return;
            try
            {
                var method = AccessTools.Method(type, "AddDavitsOptions", new[] { typeof(GameObject), typeof(GameObject), typeof(string) });
                var assets = AccessTools.Field(type, name + "Assets")?.GetValue(null) as GameObject;
                if (method == null || !assets)
                {
                    if (!noDavits) Log.Warn("Dinghies: davits for copies are not available.");
                    noDavits = true;
                    return;
                }
                method.Invoke(null, new object[] { copy, assets, name });
            }
            catch (Exception e) { Log.Warn("Dinghies: adding davits to a copy failed: " + e.Message); }
        }

        private static void StripTowingSets(GameObject template)
        {
            var setType = Mods.TypeNamed("TowableBoats.TowingSet");
            if (setType == null) return;
            try
            {
                var cleatType = Mods.TypeNamed("TowableBoats.TowingCleat");
                foreach (var set in template.GetComponentsInChildren(setType, true))
                {
                    var towing = set.transform.Find("towing set");
                    UnityEngine.Object.DestroyImmediate(set);
                    if (!towing) continue;
                    foreach (var part in towing.GetComponentsInChildren<Transform>(true))
                    {
                        var buttons = part.GetComponents<GPButtonDockMooring>();
                        if (buttons.Length < 2) continue;
                        var keep = Array.Find(buttons, b => cleatType != null && cleatType.IsInstanceOfType(b)) ?? buttons[0];
                        foreach (var button in buttons) if (button != keep) UnityEngine.Object.DestroyImmediate(button);
                    }
                }
            }
            catch (Exception e) { Log.Warn("TowableBoats: preparing a hull template failed; copies of it may not be admitted at a shipyard: " + e.Message); }
        }

        private static void StripClipMaskTrigger(GameObject template)
        {
            int stripped = 0;
            try
            {
                foreach (var part in template.GetComponentsInChildren<Transform>(true))
                {
                    var trigger = part.name == "newMask" ? part.GetComponent<InteriorEffectsTrigger>() : null;
                    if (!trigger || !HasComponent(part, "RegisterClipSurfaceInput")) continue;
                    UnityEngine.Object.DestroyImmediate(trigger);
                    var collider = part.GetComponent<Collider>();
                    if (collider) UnityEngine.Object.DestroyImmediate(collider);
                    stripped++;
                }
            }
            catch (Exception e) { Log.Warn("NANDFixes: preparing the " + template.name + " template failed; its copies may have a second interior trigger: " + e.Message); }
            if (stripped > 0) Log.Info("NANDFixes: the " + template.name + " template's clipping mask lost the interior trigger NANDFixes removes from its own (" + stripped + ").");
        }

        private static void StripFishermansStays(GameObject template, GameObject original)
        {
            var registryType = Mods.TypeNamed("MoreSailwindSails.Stays.FishermansStay.FishermansStayRegistry");
            var registry = registryType != null && original ? original.GetComponent(registryType) : null;
            if (!registry) return;
            int parts = 0, objects = 0, missed = 0;
            try
            {
                var stayType = Mods.TypeNamed("MoreSailwindSails.Stays.FishermansStay.FishermansStay");
                var stays = AccessTools.Field(registryType, "Stays")?.GetValue(registry) as IEnumerable;
                var registered = AccessTools.Field(registryType, "Parts")?.GetValue(registry) as IEnumerable;
                var auxiliary = AccessTools.Field(registryType, "AuxiliaryObjects")?.GetValue(registry) as IEnumerable<GameObject>;
                var mountField = stayType != null ? AccessTools.Field(stayType, "Mount") : null;
                var walkField = stayType != null ? AccessTools.Field(stayType, "WalkObject") : null;
                BoatRefs originalRefs = original.GetComponent<BoatRefs>(), templateRefs = template.GetComponent<BoatRefs>();
                BoatCustomParts originalParts = original.GetComponent<BoatCustomParts>(), templateParts = template.GetComponent<BoatCustomParts>();
                if (stays == null || registered == null || auxiliary == null || mountField == null || walkField == null
                    || !originalRefs || !templateRefs || !originalParts || !templateParts)
                {
                    Log.Warn("MoreSailwindSails changed; copies of " + template.name + " may not be admitted at a shipyard.");
                    return;
                }
                var indices = new List<int>();
                foreach (BoatPart part in registered) indices.Add(originalParts.availableParts.IndexOf(part));
                parts = RemoveAtIndices(templateParts.availableParts, indices);
                var added = new List<GameObject>(auxiliary);
                foreach (var stay in stays)
                {
                    if (mountField.GetValue(stay) is Mast mount && mount) added.Add(mount.gameObject);
                    if (walkField.GetValue(stay) is GameObject walk) added.Add(walk);
                }
                foreach (var go in added)
                {
                    if (!go) continue;
                    var counterpart = Counterpart(go.transform, original.transform, template.transform, CopyEngine.DeckOf(original), templateRefs.walkCol);
                    if (!counterpart) { missed++; continue; }
                    var mast = counterpart.GetComponent<Mast>();
                    if (mast && templateRefs.masts != null)
                        for (int i = 0; i < templateRefs.masts.Length; i++) if (templateRefs.masts[i] == mast) templateRefs.masts[i] = null;
                    UnityEngine.Object.DestroyImmediate(counterpart.gameObject);
                    objects++;
                }
                UnityEngine.Object.DestroyImmediate(template.GetComponent(registryType));
                var winchType = Mods.TypeNamed("MoreSailwindSails.Controls.WinchControls");
                var winches = winchType != null ? template.GetComponent(winchType) : null;
                if (winches) UnityEngine.Object.DestroyImmediate(winches);
            }
            catch (Exception e) { Log.Warn("MoreSailwindSails: preparing the " + template.name + " template failed; its copies may not be admitted at a shipyard: " + e); return; }
            Log.Info("MoreSailwindSails: the " + template.name + " template lost the Fisherman's Stays its original got (" + parts + " parts, "
                + objects + " objects" + (missed > 0 ? ", " + missed + " not found" : "") + "); its copies register their own.");
        }

        private static Transform Counterpart(Transform item, Transform originalRoot, Transform templateRoot, Transform originalDeck, Transform templateDeck)
        {
            Transform from = item.parent, to = from == originalRoot ? templateRoot : from && from == originalDeck ? templateDeck : null;
            if (!to) return null;
            int i = NthWithName(Names(to), item.name, SameNameRank(Names(from), item.GetSiblingIndex()));
            return i >= 0 ? to.GetChild(i) : null;
        }

        private static List<string> Names(Transform parent)
        {
            var names = new List<string>(parent.childCount);
            foreach (Transform child in parent) names.Add(child.name);
            return names;
        }

        internal static int SameNameRank(IList<string> siblings, int index)
        {
            int rank = 0;
            for (int i = 0; i < index; i++) if (siblings[i] == siblings[index]) rank++;
            return rank;
        }

        internal static int NthWithName(IList<string> siblings, string name, int rank)
        {
            for (int i = 0; i < siblings.Count; i++) if (siblings[i] == name && rank-- == 0) return i;
            return -1;
        }

        internal static int RemoveAtIndices<T>(List<T> list, IEnumerable<int> indices)
        {
            var sorted = new SortedSet<int>(indices);
            int removed = 0;
            foreach (int i in sorted.Reverse())
                if (i >= 0 && i < list.Count) { list.RemoveAt(i); removed++; }
            return removed;
        }

        private static bool HasComponent(Component on, string typeName)
        {
            foreach (var component in on.GetComponents<Component>())
                if (component && component.GetType().Name == typeName) return true;
            return false;
        }

        private static void RegisterWithShipyardExpansion(GameObject copy, int hull)
        {
            var type = Mods.TypeNamed("ShipyardExpansion.Plugin");
            if (type == null) return;
            try
            {
                var original = Ships.OriginalBoat(hull);
                var originalParts = original ? original.GetComponent<BoatCustomParts>() : null;
                var copyParts = copy.GetComponent<BoatCustomParts>();
                if (!originalParts || !copyParts) return;
                if (AccessTools.Field(type, "moddedBoats")?.GetValue(null) is List<BoatCustomParts> modded && modded.Contains(originalParts) && !modded.Contains(copyParts))
                    modded.Add(copyParts);
                var stock = AccessTools.Field(type, "stockParts")?.GetValue(null) as Dictionary<BoatRefs, Dictionary<BoatPart, int>>;
                var originalRefs = original.GetComponent<BoatRefs>();
                var copyRefs = copy.GetComponent<BoatRefs>();
                if (stock == null || !originalRefs || !copyRefs || !stock.TryGetValue(originalRefs, out var originalStock) || stock.ContainsKey(copyRefs)) return;
                var copyStock = new Dictionary<BoatPart, int>();
                foreach (var pair in originalStock)
                {
                    int i = originalParts.availableParts.IndexOf(pair.Key);
                    if (i >= 0 && i < copyParts.availableParts.Count) copyStock[copyParts.availableParts[i]] = pair.Value;
                }
                stock[copyRefs] = copyStock;
            }
            catch (Exception e) { Log.Warn("Shipyard Expansion: registering a copy failed: " + e.Message); }
        }
    }

    public static partial class VirtualCrew
    {
        private const string Guid = "com.zorkinian.virtualcrew";

        private static readonly string[][] KeySites =
        {
            new[] { "SailwindVirtualCrew.CrewBoatContextResolver", "GetActiveVesselKey" },
            new[] { "SailwindVirtualCrew.Plugin", "Update" },
            new[] { "SailwindVirtualCrew.Plugin", "RequestEmbarkedVesselScan" },
            new[] { "SailwindVirtualCrew.CargoAreaPainter", "GetArea" },
        };

        private static readonly MethodInfo ReplaceMethod = AccessTools.Method(typeof(string), "Replace", new[] { typeof(string), typeof(string) });
        private static readonly MethodInfo TrimMethod = AccessTools.Method(typeof(string), "Trim", Type.EmptyTypes);
        private static Func<Transform> activeWorldBoat;

        internal static void Apply(Harmony harmony)
        {
            if (!Mods.Installed(Guid)) return;
            try
            {
                if (KeysEachShip(Mods.TypeNamed("SailwindVirtualCrew.VesselIdentity")))
                {
                    Log.Info("VirtualCrew found: it keys each ship by its save index, so each ship copy has its own crew setup; nothing to patch.");
                    return;
                }
                var getActive = AccessTools.Method(Mods.TypeNamed("SailwindVirtualCrew.CrewBoatContextResolver"), "GetActiveWorldBoat");
                var targets = new List<MethodBase>();
                foreach (string[] site in KeySites)
                {
                    var type = Mods.TypeNamed(site[0]);
                    var method = type != null ? AccessTools.Method(type, site[1]) : null;
                    if (getActive == null || method == null || CountKeySites(PatchProcessor.GetOriginalInstructions(method)) != 1)
                    {
                        Log.Warn("VirtualCrew changed at " + site[0] + "." + site[1] + "; ship copies share their original's VirtualCrew setup.");
                        return;
                    }
                    targets.Add(method);
                }
                activeWorldBoat = AccessTools.MethodDelegate<Func<Transform>>(getActive);
                var transpiler = new HarmonyMethod(typeof(VirtualCrew), nameof(Transpiler));
                foreach (var method in targets) harmony.Patch(method, transpiler: transpiler);
                Log.Info("VirtualCrew found: each ship copy gets its own crew setup.");
            }
            catch (Exception e) { Log.Warn("VirtualCrew: the copy patch failed: " + e.Message); }
        }

        internal static bool KeysEachShip(Type identity) =>
            identity != null && identity.GetMethod("KeyFor", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Transform) }, null) != null;

        private static bool IsKeyTrim(IList<CodeInstruction> code, int i) =>
            i >= 3 && code[i].Calls(TrimMethod) && code[i - 1].Calls(ReplaceMethod)
            && code[i - 3].opcode == System.Reflection.Emit.OpCodes.Ldstr && (string)code[i - 3].operand == "(Clone)";

        private static int CountKeySites(IList<CodeInstruction> code)
        {
            int count = 0;
            for (int i = 0; i < code.Count; i++) if (IsKeyTrim(code, i)) count++;
            return count;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            for (int i = 0; i < code.Count; i++)
                if (IsKeyTrim(code, i))
                    code.Insert(++i, new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(VirtualCrew), nameof(KeyFor))));
            return code;
        }

        private static string numbered, numberedKey;
        private static int numberedAs;

        public static string KeyFor(string key)
        {
            if (string.IsNullOrEmpty(key) || activeWorldBoat == null) return key;
            try
            {
                var boat = activeWorldBoat();
                var saveable = boat ? boat.GetComponentInParent<SaveableObject>() : null;
                var copy = saveable ? CopyEngine.RecordOfIndex(saveable.sceneIndex) : null;
                if (copy == null) return key;
                if (numbered == null || copy.number != numberedAs || key != numberedKey)
                {
                    numbered = key + " #" + copy.number;
                    numberedKey = key;
                    numberedAs = copy.number;
                }
                return numbered;
            }
            catch { return key; }
        }
    }
}
