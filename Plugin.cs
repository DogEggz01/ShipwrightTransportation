using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace ShipwrightAndTransport
{

    [BepInPlugin(Guid, PluginName, Version)]
    [BepInIncompatibility(StorageGuid)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "DogEggz.ShipwrightTransport", PluginName = "Shipwright and Transport", Version = "0.2.5";
        internal const string StorageGuid = "DogEggz.ShipwrightandStorage";

        internal static Plugin Instance;
        internal static ConfigEntry<KeyboardShortcut> StatusKey;
        internal static ConfigEntry<bool> InstantShips;
        internal static ConfigEntry<bool> UnlockVisitedPlates;
        internal static ConfigEntry<float> CargoFeePercent;
        private static Harmony harmony;
        private static bool latePatched;

        private void Awake()
        {
            Instance = this;
            var debugLog = Config.Bind("Debug", "Log", false, "Also log Shipwright's saving steps and the scenes the game loads.");
            StatusKey = Config.Bind("Debug", "Status key", new KeyboardShortcut(KeyCode.F6, KeyCode.LeftControl),
                "Writes Shipwright's view of your ships, the shipyards and their fees to the BepInEx log.");
            InstantShips = Config.Bind("Building", "Instant ships", false,
                "On: ordering a ship finishes it at once, with no materials and no building time, and it goes straight into storage at that " +
                "shipyard. The building fee is still paid. An order already open finishes at the next clock check.");
            UnlockVisitedPlates = Config.Bind("Plates", "Unlock visited regions", false,
                "Off: each shipyard sells only its own region's two name plates. On: once you have visited one of a region's shipyards " +
                "(used or looked at its documents), that region's two plates are sold at every shipyard too. Visits count whether this is on or off.");
            CargoFeePercent = Config.Bind("Storage", "Cargo fee percent", Fees.CargoDailyPercentDefault, new ConfigDescription(
                "The daily storage fee's cargo part: this percent of the value of the cargo stored with the ship, on top of the shipyard fee. " +
                "1, 0.75, 0.5, 0.25 or 0. A change counts at once, for every day a ship has already been stored too.",
                new AcceptableValueList<float>(Fees.CargoDailyPercents)));
            Log.Init(Logger, debugLog);
            PlateBundle.Load(Path.GetDirectoryName(Info.Location));
            Patch();
            Sailing.Voyages.Init(Config, harmony);
            SceneManager.sceneLoaded += OnSceneLoaded;
            Log.Info(PluginName + " " + Version + " loaded");
        }

        private static void Patch()
        {
            harmony = new Harmony(Guid);
            foreach (var type in AccessTools.GetTypesFromAssembly(typeof(Plugin).Assembly))
            {
                if (type.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0) continue;
                try { harmony.CreateClassProcessor(type).Patch(); }
                catch (Exception e) { Log.Error("Patch " + type.Name + " failed: " + e.Message); }
            }
        }

        private void Update()
        {
            if (StatusKey.Value.IsDown()) Status.Write();
            Step(PlateFaces.Tick);
            Step(Notify.Tick);
            if (State.Off || !GameState.playing || GameState.currentlyLoading) return;
            Step(Parking.Tick);
            Step(() => Transport.Tick());
            Step(Wharves.Tick);
            Step(FleetKeeping.Tick);
            Step(Sailing.Voyages.Update);
            Step(() => Orders.Tick());
            Step(DropAreas.Tick);
        }

        private void FixedUpdate()
        {
            if (State.Off || !GameState.playing || GameState.currentlyLoading) return;
            Step(Sailing.Voyages.FixedUpdate);
        }

        private static void Step(Action tick)
        {
            try { tick(); }
            catch (Exception e) { Log.Error("Tick failed: " + e); }
        }

        internal static int ScenesHandled;

        internal static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            ScenesHandled++;
            DropAreas.Look();
            Log.Debug("scene loaded: " + scene.name + " (build index " + scene.buildIndex + ", " + mode + ")");
            if (!SaveLoadManager.instance || SaveLoadManager.instance.gameObject.scene != scene) return;
            try { CopyEngine.CaptureTemplates(); }
            catch (Exception e) { Log.Error("Capturing the hull templates failed: " + e); }
            if (latePatched) return;
            latePatched = true;
            try { Compat.Mods.ApplyLatePatches(harmony); }
            catch (Exception e) { Log.Error("Patching other mods failed: " + e); }
        }
    }

    [HarmonyPatch(typeof(SceneManager), "Internal_SceneLoaded")]
    internal static class SceneLoadedGuard
    {
        private static bool reported;

        private static void Prefix(out int __state) => __state = Plugin.ScenesHandled;

        private static void Finalizer(Exception __exception, int __state, Scene __0, LoadSceneMode __1)
        {
            if (__exception == null || Plugin.ScenesHandled != __state) return;
            if (!reported)
            {
                reported = true;
                Log.Warn("Another mod's sceneLoaded handler threw before Shipwright's (" + __exception.GetType().Name + ": " + __exception.Message +
                    "); Shipwright's runs after it, on this and every later scene load.");
            }
            Plugin.OnSceneLoaded(__0, __1);
        }
    }

    internal static class Log
    {
        private static ManualLogSource source;
        private static ConfigEntry<bool> debug;

        internal static void Init(ManualLogSource logSource, ConfigEntry<bool> debugLog) { source = logSource; debug = debugLog; }
        internal static bool Verbose => debug != null && debug.Value;

        internal static void Debug(string message) { if (Verbose) source?.LogInfo(message); }
        internal static void Info(string message) => source?.LogInfo(message);
        internal static void Warn(string message) => source?.LogWarning(message);
        internal static void Error(string message) => source?.LogError(message);
    }

    internal static class Notify
    {
        internal const int MaxLineLength = 29, MaxLines = 3;

        internal static bool Fits(string text)
        {
            if (string.IsNullOrEmpty(text)) return true;
            int lines = 1, length = 0;
            foreach (char c in text)
            {
                if (c != '\n') { if (++length > MaxLineLength) return false; }
                else if (++lines > MaxLines) return false;
                else length = 0;
            }
            return true;
        }

        internal static string Wrap(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('\n') >= 0) return text;
            var lines = new List<string>();
            string line = "";
            foreach (var word in text.Split(' '))
            {
                if (word.Length == 0) continue;
                if (line.Length > 0 && line.Length + 1 + word.Length > MaxLineLength && lines.Count < MaxLines - 1) { lines.Add(line); line = word; }
                else line = line.Length == 0 ? word : line + " " + word;
            }
            lines.Add(line);
            return string.Join("\n", lines.ToArray());
        }

        internal static void Show(string text, float seconds = 0f)
        {
            if (!Fits(text)) Log.Warn("Notification too long for the scroll: \"" + text.Replace("\n", " / ") + "\"");
            if (!NotificationUi.instance) return;
            if (seconds > 0f) NotificationUi.instance.ShowNotification(text, seconds);
            else NotificationUi.instance.ShowNotification(text);
        }

        private static readonly Queue<string> waiting = new Queue<string>();
        private static float nextAt;
        internal const float Seconds = 3f;

        internal static void Later(string text)
        {
            waiting.Enqueue(text);
            Tick();
        }

        internal static void Tick()
        {
            if (waiting.Count == 0 || Time.time < nextAt || Board.Previewing) return;
            Show(waiting.Dequeue());
            nextAt = Time.time + Seconds;
        }
    }

    internal static class GameAccess
    {
        private static readonly HashSet<string> reported = new HashSet<string>();

        private static void Report(string member, Exception e = null)
        {
            if (reported.Add(member)) Log.Error("Game member not found or failed: " + member + (e != null ? " (" + e + ")" : ""));
        }

        private static readonly MethodInfo CacheItems = AccessTools.Method(typeof(BoatLocalItems), "CacheItemsOnOutOfRange", Type.EmptyTypes);
        private static readonly MethodInfo ItemExitBoat = AccessTools.Method(typeof(ShipItem), "ExitBoat", Type.EmptyTypes);
        private static readonly FieldInfo ItemStayedEmbarkCol = AccessTools.Field(typeof(ShipItem), "currentlyStayedEmbarkCol");
        private static readonly MethodInfo AnchorRelease = AccessTools.Method(typeof(Anchor), "ReleaseAnchor", Type.EmptyTypes);
        private static readonly MethodInfo AdmitShipMethod = AccessTools.Method(typeof(Shipyard), "AdmitShip", new[] { typeof(GameObject) });
        private static readonly MethodInfo MoveShipMethod = AccessTools.Method(typeof(Shipyard), "MoveShip", new[] { typeof(Transform), typeof(Transform), typeof(bool), typeof(bool) });
        private static readonly FieldInfo YardCurrentShip = AccessTools.Field(typeof(Shipyard), "currentShip");
        private static readonly FieldInfo HorizonCooldown = AccessTools.Field(typeof(BoatHorizon), "updateCooldown");
        private static readonly MethodInfo HorizonDistanceCheck = AccessTools.Method(typeof(BoatHorizon), "DistanceCheck", Type.EmptyTypes);
        private static readonly FieldInfo BoatRecovered = AccessTools.Field(typeof(Recovery), "boatRecovered");
        private static readonly FieldInfo HintsInMissionUI = AccessTools.Field(typeof(Hints), "inMissionUI");
        private static readonly FieldInfo PCParent = AccessTools.Field(typeof(MissionListUI), "PCparent");
        private static readonly FieldInfo ShipyardUIRoot = AccessTools.Field(typeof(ShipyardUI), "ui");

        internal static int PackCargo(BoatLocalItems items, out float pounds)
        {
            pounds = 0f;
            if (!items) return 0;
            int value = 0;
            try
            {
                var saveable = items.GetComponent<SaveableObject>();
                int index = saveable ? saveable.sceneIndex : 0;
                if (!CacheHoldsItems(items))
                {
                    LeaveWithTheirCrates(index);
                    FreeCrateScreen(index);
                    value = Storage.CargoValue(index);
                    pounds = Weights.CargoPounds(index, null);
                    CacheItems.Invoke(items, null);
                    CacheFrames.Packed(index, items.transform.rotation);
                }
                else
                {
                    CacheFrames.KeepIfPacked(index, items, items.transform.rotation);
                    value = Storage.CargoAboard(index, items);
                    pounds = Weights.CargoPounds(index, items);
                }
                items.SetItemsLoaded(true);
            }
            catch (Exception e) { Report("BoatLocalItems.CacheItemsOnOutOfRange", e); }
            return value;
        }

        internal static bool CacheHoldsItems(BoatLocalItems items)
        {
            if (!items) return false;
            var cached = items.GetCachedItems();
            return cached != null && cached.Count > 0;
        }

        internal static bool StaysWithCrate(int itemParent, int herIndex, int crateId, int itemId, bool crateInWorld, int crateParent) =>
            herIndex > 0 && itemParent == herIndex && crateId != 0 && crateId != itemId && crateInWorld && crateParent >= -1 && crateParent != herIndex;

        private static void LeaveWithTheirCrates(int index)
        {
            var prefabs = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentPrefabs() : null;
            if (index <= 0 || prefabs == null) return;
            var byId = new Dictionary<int, SaveablePrefab>();
            foreach (var prefab in prefabs) if (prefab) byId[prefab.instanceId] = prefab;
            var leaving = new List<KeyValuePair<SaveablePrefab, int>>();
            foreach (var prefab in prefabs)
            {
                if (!prefab || prefab.currentCrateId == 0) continue;
                bool inWorld = byId.TryGetValue(prefab.currentCrateId, out var crate) && crate;
                int crateParent = inWorld ? crate.GetParentObject() : 0;
                if (StaysWithCrate(prefab.GetParentObject(), index, prefab.currentCrateId, prefab.instanceId, inWorld, crateParent))
                    leaving.Add(new KeyValuePair<SaveablePrefab, int>(prefab, crateParent));
            }
            if (leaving.Count == 0) return;
            var names = new List<string>();
            foreach (var pair in leaving)
            {
                LeaveShip(pair.Key, pair.Value > 0 ? pair.Value : -1);
                names.Add(pair.Key.name);
            }
            Log.Info("Left " + leaving.Count + " item(s) in their crates off " + Ships.NameOf(index) + ", not packed with it: " + string.Join(", ", names.ToArray()) + ".");
        }

        private static void FreeCrateScreen(int index)
        {
            var tracker = CrateInventoryUI.instance ? CrateUITracker?.GetValue(CrateInventoryUI.instance) as Transform : null;
            var prefabs = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentPrefabs() : null;
            if (!tracker || !tracker.parent || prefabs == null) return;
            foreach (var prefab in prefabs)
            {
                if (!prefab || prefab.GetParentObject() != index || !prefab.GetComponent<CrateInventory>() || !tracker.IsChildOf(prefab.transform)) continue;
                tracker.SetParent(null, true);
                return;
            }
        }

        private static readonly FieldInfo CrateUITracker = AccessTools.Field(typeof(CrateInventoryUI), "localPosTracker");

        internal static void LeaveShip(SaveablePrefab prefab, int parent)
        {
            if (!prefab) return;
            var item = prefab.GetComponent<ShipItem>();
            if (item)
            {
                try { ItemStayedEmbarkCol.SetValue(item, null); }
                catch (Exception e) { Report("ShipItem.currentlyStayedEmbarkCol", e); }
                try { ItemExitBoat.Invoke(item, null); }
                catch (Exception e) { Report("ShipItem.ExitBoat", e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e); }
            }
            prefab.SetParentObject(parent);
        }

        internal static bool UnpackWhenNear(BoatLocalItems items) => MarkCache(items, false);

        internal static bool KeepPacked(BoatLocalItems items) => MarkCache(items, true);

        private static bool MarkCache(BoatLocalItems items, bool loaded)
        {
            if (!CacheHoldsItems(items)) return false;
            items.SetItemsLoaded(loaded);
            return true;
        }

        internal static bool ReleaseAnchor(Anchor anchor)
        {
            if (!anchor || !anchor.IsSet()) return false;
            try { AnchorRelease.Invoke(anchor, null); return true; }
            catch (Exception e) { Report("Anchor.ReleaseAnchor", e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e); return false; }
        }

        internal static bool AdmitShip(Shipyard yard, GameObject ship)
        {
            try { AdmitShipMethod.Invoke(yard, new object[] { ship }); return true; }
            catch (Exception e) { Report("Shipyard.AdmitShip", e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e); return false; }
        }

        internal static bool ActivateDocuments(Shipyard yard, GameObject ship)
        {
            var area = Shipyards.BoatsInArea(yard);
            bool added = !area.Contains(ship);
            if (added) area.Add(ship);
            try { yard.ActivateDocuments(); }
            catch (Exception e) { Report("Shipyard.ActivateDocuments", e); return false; }
            finally { if (added) area.Remove(ship); }
            return GameState.currentShipyard == yard && yard.GetCurrentBoat() == ship;
        }

        internal static void CloseHalfAdmit(Shipyard yard)
        {
            try
            {
                BoatCamera.instance.SwitchOff();
                YardCurrentShip.SetValue(yard, null);
                var rotator = yard.GetComponent<ShipyardCameraRotator>();
                if (rotator) rotator.enabled = false;
                if (ShipyardUI.instance) ShipyardUI.instance.HideUI();
                MouseLook.ToggleMouseLook(true);
                MouseLook.ToggleMouseLookAndCursor(true);
            }
            catch (Exception e) { Report("Shipyard.DischargeShip's steps", e); }
            finally
            {
                GameState.currentShipyard = null;
                GameState.currentBoat = null;
            }
        }

        internal static void ReleaseShip(Shipyard yard, Transform ship)
        {
            try { yard.StartCoroutine((IEnumerator)MoveShipMethod.Invoke(yard, new object[] { ship, yard.shipReleasePosition, false, true })); }
            catch (Exception e) { Report("Shipyard.MoveShip", e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e); }
        }

        internal static void RefreshHorizon(Component boat)
        {
            if (!boat) return;
            try
            {
                foreach (var horizon in boat.GetComponentsInChildren<BoatHorizon>(true))
                {
                    HorizonCooldown.SetValue(horizon, 0f);
                    bool near = Refs.observerMirror && Vector3.Distance(horizon.transform.position, Refs.observerMirror.transform.position) <= 1000f;
                    if (!near) continue;
                    HorizonDistanceCheck.Invoke(horizon, null);
                    var root = horizon.transform.parent;
                    if (root && !root.gameObject.activeSelf && horizon.distanceToPlayer < horizon.fullySunkDistance) root.gameObject.SetActive(true);
                }
            }
            catch (Exception e) { Report("BoatHorizon.DistanceCheck", e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e); }
        }

        internal static bool ClearStaleShift(Component boat)
        {
            if (!boat || WorldShifting()) return false;
            try
            {
                var shifting = boat.GetComponent<ShiftingRigidbody>();
                if (!shifting || !shifting.gameObject.activeInHierarchy) return false;
                var probes = boat.GetComponent<Crest.BoatProbes>();
                if (!shifting.IsShifting() && !(probes && probes.dontUpdateVelocity)) return false;
                shifting.RestoreMomentum();
                return true;
            }
            catch (Exception e) { Report("ShiftingRigidbody.RestoreMomentum", e); return false; }
        }

        private static readonly AccessTools.FieldRef<FloatingOriginManager, bool> ManagerShifting = Shifting();

        private static AccessTools.FieldRef<FloatingOriginManager, bool> Shifting()
        {
            try { return AccessTools.FieldRefAccess<FloatingOriginManager, bool>("shifting"); }
            catch (Exception e) { Report("FloatingOriginManager.shifting", e); return null; }
        }

        internal static bool WorldShifting() => FloatingOriginManager.ShiftingThisFrame ||
            ManagerShifting != null && FloatingOriginManager.instance && ManagerShifting(FloatingOriginManager.instance);

        internal static void SetBoatRecovered()
        {
            try { BoatRecovered.SetValue(null, true); }
            catch (Exception e) { Report("Recovery.boatRecovered", e); }
        }

        internal static void ForgetMissionUI()
        {
            try { if (Hints.instance) HintsInMissionUI.SetValue(Hints.instance, false); }
            catch (Exception e) { Report("Hints.inMissionUI", e); }
        }

        internal static Transform MissionBoardAnchor(MissionListUI list)
        {
            try { return list ? (Transform)PCParent.GetValue(list) : null; }
            catch (Exception e) { Report("MissionListUI.PCparent", e); return null; }
        }

        internal static GameObject ShipyardMenu(ShipyardUI ui)
        {
            try { return ui ? (GameObject)ShipyardUIRoot.GetValue(ui) : null; }
            catch (Exception e) { Report("ShipyardUI.ui", e); return null; }
        }

        internal static T Get<T>(object instance, string field) where T : class
        {
            try { return instance == null ? null : AccessTools.Field(instance.GetType(), field).GetValue(instance) as T; }
            catch (Exception e) { Report(instance.GetType().Name + "." + field, e); return null; }
        }
    }

    internal static class GameClock
    {
        internal static int Day => GameState.day;
        internal static double Hours => GameState.day * 24.0 + (Sun.sun ? Sun.sun.globalTime : 0f);

        internal static int DayOf(double hours) => (int)Math.Floor(hours / 24.0);
    }

    internal static class Fees
    {
        internal static int Round(float value) => (int)Math.Round(value);

        internal static int DailyUnits(int price) => Round((float)price * 3.5f);

        internal static int Coins(int units, float rate) => Round((float)(units * rate));

        internal static int DailyStorage(int price, float rate) => Coins(DailyUnits(price), rate);

        internal const float CargoDailyPercentDefault = 1f, CargoTransportShare = 0.2f;
        internal static readonly float[] CargoDailyPercents = { 1f, 0.75f, 0.5f, 0.25f, 0f };

        internal static float CargoDailyPercent
        {
            get
            {
                float percent = Plugin.CargoFeePercent != null ? Plugin.CargoFeePercent.Value : CargoDailyPercentDefault;
                return Array.IndexOf(CargoDailyPercents, percent) >= 0 ? percent : CargoDailyPercentDefault;
            }
        }

        internal static int CargoDailyUnits(int cargoUnits) => CargoDailyUnits(cargoUnits, CargoDailyPercent);

        internal static int CargoDailyUnits(int cargoUnits, float percent) => Round((float)Math.Max(0, cargoUnits) * (percent * 0.01f));

        internal static int CargoTransportUnits(int cargoUnits) => Round((float)Math.Max(0, cargoUnits) * CargoTransportShare);

        internal static int StorageUnits(int shipUnits, int cargoUnits) => shipUnits + CargoDailyUnits(cargoUnits);

        internal static bool FreeStorage(ShipyardInfo info) => info != null && info.Wharf;

        internal static bool FreeStorage(string shipyard) => FreeStorage(Shipyards.ByName(shipyard));

        internal static int StorageDays(int today, int dayStored) => Math.Max(0, today - dayStored);

        internal static int StorageDue(int days, int daily) => (int)Math.Min(int.MaxValue, Math.Max(0L, (long)days * daily));

        internal static int BuildingFee(int price, float rate)
        {
            float half = (float)price * 0.5f;
            float local = half * rate;
            return Round(local / 0.006f);
        }

        internal const float SaleShare = 0.8f;

        internal static int SaleShip(int price, float rate) => Round(SaleShare * ((float)Math.Max(0, price) / 0.006f) * rate);

        internal static int SaleCargo(int cargoUnits, float rate) => Round(SaleShare * (float)Math.Max(0, cargoUnits) * rate);

        internal static int SaleNet(int ship, int cargo, int due) =>
            (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, (long)ship + cargo - due));

        internal const float NormalPerMetre = 0.6f, OtherYardPerMetre = 0.8f, TowPerMetre = 1f;

        internal static int TransportUnits(float lengthM, int miles, float perMetre)
        {
            float perMile = perMetre * lengthM;
            return Round(perMile * miles);
        }

        internal static int TransportFee(float lengthM, int miles, int cargoUnits, float rate, float perMetre) =>
            Coins(TransportUnits(lengthM, miles, perMetre) + CargoTransportUnits(cargoUnits), rate);

        internal static int TugFee(float lengthM, int miles, float rate) => Coins(TransportUnits(lengthM, miles, TowPerMetre), rate);

        internal static readonly int[] PlatePrice = { 550, 4750, 1250, 15 };

        internal static int PlatePriceAt(int currency, float scale) =>
            Math.Max(1, (int)Math.Round(PlatePrice[currency] * Math.Round((decimal)PlateData.CleanScale(scale), 1), MidpointRounding.AwayFromZero));

        internal const float FeetPerMetre = 3.28084f, CarriedBelowMetres = 9.75f;

        internal static float TransportKnots(float lengthM)
        {
            float feet = lengthM < CarriedBelowMetres ? 100f : lengthM * FeetPerMetre;
            return 0.7f * 1.34f * (float)Math.Sqrt(feet);
        }

        internal const float SlowestLoadFactor = 0.5f;
        internal const double LoadExponent = 0.37;

        internal static float LoadFactor(float massLb, float cargoLb) =>
            massLb <= 0f || cargoLb <= 0f ? 1f : Math.Max(SlowestLoadFactor, (float)Math.Pow(massLb / (massLb + cargoLb), LoadExponent));

        internal static float TransportKnots(float lengthM, float massLb, float cargoLb) =>
            TransportKnots(lengthM) * (lengthM < CarriedBelowMetres ? 1f : LoadFactor(massLb, cargoLb));

        internal static double SeaHours(int miles, float knots) => knots > 0f ? miles / (double)knots : 0.0;

        internal static string AtSea(double hours)
        {
            if (hours < 24.0)
            {
                int h = Math.Max(1, (int)Math.Round(hours));
                return h + (h == 1 ? " hour at sea" : " hours at sea");
            }
            int days = Round((float)(hours / 24.0));
            return days + (days == 1 ? " day at sea" : " days at sea");
        }

        internal static string Remaining(double hours)
        {
            if (hours < 24.0)
            {
                int h = Math.Max(1, (int)Math.Ceiling(hours));
                return h + (h == 1 ? " hour" : " hours");
            }
            int days = (int)Math.Floor(hours / 24.0);
            return days + (days == 1 ? " day" : " days");
        }
    }

    internal static class Money
    {
        internal static readonly string[] Names = { "Al'Ankh Lions", "Emerald Dragons", "Aestrin Crowns", "Gold Lions" };
        internal static readonly string[] Short = { "Lions", "Dragons", "Crowns", "Gold" };
        internal static readonly float[] StartingRates = { 0.22f, 1.9f, 0.5f, 0.006f };

        internal static float Rate(int currency)
        {
            var market = CurrencyMarket.instance;
            return market && market.currentPrices != null && currency >= 0 && currency < market.currentPrices.Length
                ? market.currentPrices[currency] : StartingRates[currency];
        }

        internal static string Amount(int amount) => amount.ToString(CultureInfo.InvariantCulture);

        internal static bool Pay(int currency, int amount)
        {
            if (amount < 0 || PlayerGold.currency == null) return false;
            if (PlayerGold.currency[currency] < amount) { Notify.Show("Not enough money."); return false; }
            PlayerGold.currency[currency] -= amount;
            if (UISoundPlayer.instance) UISoundPlayer.instance.PlayGoldSound();
            if (DayLogs.instance) DayLogs.instance.dayLogs[currency].LogTransaction(-amount, TransactionCategory.boat);
            return true;
        }

        internal static void Receive(int currency, int amount)
        {
            if (amount <= 0 || PlayerGold.currency == null) return;
            PlayerGold.currency[currency] += amount;
            if (UISoundPlayer.instance) UISoundPlayer.instance.PlayGoldSound();
            if (DayLogs.instance) DayLogs.instance.dayLogs[currency].LogTransaction(amount, TransactionCategory.boat);
        }

        internal static void Refund(int currency, int amount)
        {
            if (amount <= 0 || PlayerGold.currency == null) return;
            PlayerGold.currency[currency] += amount;
            if (DayLogs.instance) DayLogs.instance.dayLogs[currency].LogTransaction(amount, TransactionCategory.boat);
        }
    }

    internal static class Ports
    {
        internal const int TestPort = 7;

        internal static IEnumerable<Port> All()
        {
            if (Port.ports == null) yield break;
            foreach (var port in Port.ports)
                if (port && port.portIndex != TestPort) yield return port;
        }

        internal static Port Nearest(Vector3 position)
        {
            Port best = null; float bestDistance = float.MaxValue;
            foreach (var port in All())
            {
                var offset = port.transform.position - position;
                float distance = offset.x * offset.x + offset.z * offset.z;
                if (distance < bestDistance) { best = port; bestDistance = distance; }
            }
            return best;
        }

        internal static Port ByName(string name)
        {
            foreach (var port in All())
                if (port.GetPortName() == name) return port;
            return null;
        }
    }

    internal sealed class ShipyardInfo
    {
        internal readonly string Name;
        internal readonly int Currency;
        internal readonly int[] Builds;
        internal readonly bool OldChronian;
        internal readonly string Main;
        internal bool Wharf => Main != null;

        internal ShipyardInfo(string name, int currency, int[] builds, bool oldChronian, string main = null)
        {
            Name = name; Currency = currency; Builds = builds; OldChronian = oldChronian; Main = main;
        }
    }

    internal static class Shipyards
    {
        internal static readonly ShipyardInfo[] Table =
        {
            new ShipyardInfo("Gold Rock City", 0, new[] { 10, 20, 30 }, false),
            new ShipyardInfo("Fort Aestrin", 2, new[] { 40, 50 }, false),
            new ShipyardInfo("Dragon Cliffs", 1, new[] { 90, 80 }, false),
            new ShipyardInfo("Kicia Bay", 1, new[] { 70 }, false),
            new ShipyardInfo("Chronos", 2, new int[0], true),
            new ShipyardInfo("Oasis", 0, new int[0], false, "Gold Rock City"),
            new ShipyardInfo("Serpent Isle", 1, new int[0], false, "Dragon Cliffs"),
            new ShipyardInfo("Firefly Grotto", 2, new int[0], false, "Fort Aestrin"),
        };

        internal static ShipyardInfo ByName(string name)
        {
            foreach (var info in Table)
                if (info.Name == name) return info;
            return null;
        }

        internal static bool Present(ShipyardInfo info) => info.Wharf ? Wharves.Stands(info) : !info.OldChronian || Compat.Mods.OldChronian;

        internal static Shipyard[] Loaded() => UnityEngine.Object.FindObjectsOfType<Shipyard>();

        internal static ShipyardDocuments Documents(Shipyard yard)
        {
            foreach (var documents in UnityEngine.Object.FindObjectsOfType<ShipyardDocuments>())
                if (documents.shipyard == yard) return documents;
            return null;
        }

        internal static Vector3 DocumentsPosition(Shipyard yard)
        {
            var documents = Documents(yard);
            return documents ? documents.transform.position : yard.transform.position;
        }

        internal static string PortOf(Shipyard yard)
        {
            var port = yard ? Ports.Nearest(DocumentsPosition(yard)) : null;
            return port ? port.GetPortName() : null;
        }

        private static readonly Dictionary<int, ShipyardInfo> known = new Dictionary<int, ShipyardInfo>();

        internal static ShipyardInfo InfoOf(Shipyard yard)
        {
            if (!yard) return null;
            int id = yard.GetInstanceID();
            if (known.TryGetValue(id, out var info)) return info;
            info = Wharves.InfoOf(yard);
            if (info != null) { known[id] = info; return info; }
            info = ByName(PortOf(yard));
            if (info != null && info.Wharf) info = null;
            if (info != null && !info.OldChronian && IsModded(yard.transform))
            {
                Log.Info("Shipyard '" + yard.name + "' near " + info.Name + " was added by a mod; only the game's own shipyard there is served.");
                info = null;
            }
            if (info != null && info.Currency != yard.region)
                Log.Warn("Shipyard " + info.Name + " uses currency " + yard.region + ", not " + info.Currency + "; its own is used.");
            known[id] = info;
            return info;
        }

        internal static bool IsModded(Transform yard)
        {
            for (var t = yard; t; t = t.parent)
                if (IsCloneName(t.name)) return true;
            return false;
        }

        internal static bool IsCloneName(string name) => name != null && name.EndsWith("(Clone)", StringComparison.Ordinal);

        private static AccessTools.FieldRef<Shipyard, List<GameObject>> boatsInTrigger;
        private static bool boatsInTriggerTried;

        internal static List<GameObject> BoatsInArea(Shipyard yard)
        {
            if (!boatsInTriggerTried)
            {
                boatsInTriggerTried = true;
                try { boatsInTrigger = AccessTools.FieldRefAccess<Shipyard, List<GameObject>>("boatsInTrigger"); }
                catch (Exception e) { Log.Error("Shipyard.boatsInTrigger not found: " + e.Message); }
            }
            var boats = yard && boatsInTrigger != null ? boatsInTrigger(yard) : null;
            return boats ?? new List<GameObject>();
        }
    }

    internal static class Wharves
    {
        internal sealed class Stood { internal ShipyardInfo Info; internal int House; }

        private const float CheckEvery = 60f, TickGap = 5f;
        private static readonly List<Stood> standing = new List<Stood>();
        private static readonly HashSet<string> notKnown = new HashSet<string>();

        internal static List<Stood> Match(int[] houses, Func<int, string> portName, Action<int, string> unknown = null)
        {
            var list = new List<Stood>();
            if (houses == null) return list;
            foreach (int house in houses)
            {
                string name = portName(house);
                var info = Shipyards.ByName(name);
                if (info == null || !info.Wharf) { unknown?.Invoke(house, name); continue; }
                if (!list.Exists(s => s.Info == info)) list.Add(new Stood { Info = info, House = house });
            }
            return list;
        }

        internal static void Refresh()
        {
            standing.Clear();
            standing.AddRange(Match(Compat.EconomyOverhaul.WharfHouses(), PortName, (house, name) =>
            {
                if (notKnown.Add(house + " " + name))
                    Log.Warn("EconomyOverhaul has a wharf at house " + house + " (" + (name ?? "no port") + "), which Shipwright doesn't know; it isn't served.");
            }));
        }

        private static string PortName(int house)
        {
            int index = Compat.EconomyOverhaul.WharfPort(house);
            var ports = Port.ports;
            var port = index >= 0 && ports != null && index < ports.Length ? ports[index] : null;
            return port ? port.GetPortName() : null;
        }

        internal static bool Stands(ShipyardInfo info)
        {
            foreach (var wharf in standing)
                if (wharf.Info == info) return true;
            return false;
        }

        internal static ShipyardInfo InfoOf(Shipyard yard)
        {
            Refresh();
            foreach (var wharf in standing)
            {
                var documents = Compat.EconomyOverhaul.WharfDocuments(wharf.House);
                var paper = documents ? documents.GetComponent<ShipyardDocuments>() : null;
                if (paper && paper.shipyard == yard) return wharf.Info;
            }
            return null;
        }

        internal static float LostAfterSeconds = 30f;
        private static readonly Dictionary<string, float> missingSince = new Dictionary<string, float>();
        private static float nextCheck, lastTick;

        internal static void Tick()
        {
            float now = Time.unscaledTime;
            if (now - lastTick > TickGap) missingSince.Clear();
            lastTick = now;
            if (now < nextCheck) return;
            nextCheck = now + CheckEvery;
            Refresh();
            double hours = GameClock.Hours;
            foreach (var info in Shipyards.Table)
            {
                if (!info.Wharf) continue;
                if (Stands(info) || !Holds(State.Save, info.Name, hours)) { missingSince.Remove(info.Name); continue; }
                if (!missingSince.TryGetValue(info.Name, out float since))
                {
                    missingSince[info.Name] = now;
                    Log.Info("The wharf at " + info.Name + " isn't standing and ships are stored there or bound for it: they go to " + info.Main + " if it is still gone at the next check (" + CheckEvery.ToString("0") + " s).");
                    continue;
                }
                if (now - since < LostAfterSeconds) continue;
                missingSince.Remove(info.Name);
                var moved = MoveOut(State.Save, info.Name, info.Main, hours);
                if (moved.Count == 0) continue;
                var names = moved.ConvertAll(Ships.NameOf);
                Log.Info("The wharf at " + info.Name + " is gone: " + string.Join(", ", names.ToArray()) + " moved to " + info.Main + " (stored there, or bound there now), nothing charged.");
                Notify.Later(Moved(names[0], moved.Count, info.Name, info.Main));
                if (Board.IsOpen) Board.Instance.Refresh();
            }
        }

        internal static bool Holds(ShipwrightSave save, string wharf, double hours)
        {
            foreach (var record in save.stored)
                if (record.shipyard == wharf) return true;
            foreach (var transport in save.transports)
                if (transport.to == wharf || WaitsAt(transport, wharf, hours)) return true;
            return false;
        }

        private static bool WaitsAt(TransportRecord transport, string wharf, double hours) =>
            !transport.tow && transport.from == wharf && hours < transport.departHour;

        internal static List<int> MoveOut(ShipwrightSave save, string wharf, string main, double hours)
        {
            var moved = new List<int>();
            int today = GameClock.DayOf(hours);
            foreach (var record in save.stored)
                if (record.shipyard == wharf)
                {
                    record.shipyard = main;
                    record.dayStored = Math.Max(record.dayStored, today);
                    moved.Add(record.saveIndex);
                }
            foreach (var transport in save.transports.ToArray())
            {
                bool waited = WaitsAt(transport, wharf, hours);
                if (transport.to != wharf && !waited) continue;
                if (transport.to == wharf) transport.to = main;
                if (waited) transport.from = main;
                if (!moved.Contains(transport.saveIndex)) moved.Add(transport.saveIndex);
                if (transport.tow || transport.from != transport.to || hours >= transport.departHour) continue;
                save.transports.Remove(transport);
                var stored = save.stored.Find(s => s.saveIndex == transport.saveIndex);
                if (stored != null) stored.dayStored = GameClock.DayOf(transport.departHour);
            }
            return moved;
        }

        internal static string Moved(string ship, int count, string wharf, string main) =>
            (count == 1 ? ship : count + " ships") + " moved from\n" + wharf + " to\n" + main + " shipyard.";
    }

    internal sealed class OwnedShip
    {
        internal int Index;
        internal int Hull;
        internal PurchasableBoat Boat;
        internal string Type;
        internal int Number;
        internal string Name;
        internal int Price;
    }

    internal static class Ships
    {
        internal static List<OwnedShip> Owned(List<PurchasableBoat> rented = null)
        {
            var ships = new List<OwnedShip>();
            var objects = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentObjects() : null;
            if (objects != null)
                foreach (var saveable in objects)
                {
                    if (!saveable || saveable.sceneIndex <= 0 || !saveable.extraSetting) continue;
                    var boat = saveable.GetComponent<PurchasableBoat>();
                    if (!boat || boat.isHouse || !saveable.GetComponent<BoatRefs>()) continue;
                    if (Compat.EconomyOverhaul.IsRented(saveable.sceneIndex)) { rented?.Add(boat); continue; }
                    ships.Add(Describe(saveable.sceneIndex, boat));
                }
            foreach (var copy in State.Save.copies)
                if (!copy.spawned && Storage.RecordOf(CopyEngine.IndexOf(copy.k)) != null)
                    ships.Add(Describe(CopyEngine.IndexOf(copy.k), null));
            ships.Sort((a, b) => a.Type != b.Type ? string.CompareOrdinal(a.Type, b.Type) : a.Number.CompareTo(b.Number));
            return ships;
        }

        internal static OwnedShip Find(int index)
        {
            foreach (var ship in Owned())
                if (ship.Index == index) return ship;
            return null;
        }

        internal static OwnedShip Describe(int index, PurchasableBoat boat)
        {
            var ship = new OwnedShip { Index = index, Hull = index, Boat = boat, Number = 1 };
            var copy = CopyEngine.RecordOfIndex(index);
            if (copy != null)
            {
                ship.Hull = copy.hull;
                ship.Number = copy.number;
                ship.Type = ShipTypes.Name(copy.hull, null);
                var original = OriginalBoat(copy.hull);
                ship.Price = boat ? boat.price : original ? original.price : 0;
            }
            else
            {
                ship.Type = ShipTypes.Name(index, boat ? boat.name : null);
                ship.Price = boat ? boat.price : 0;
            }
            ship.Name = ShipNames.Display(State.Save, index, ship.Type, ship.Number);
            return ship;
        }

        internal static string NameOf(int index) => Describe(index, BoatOf(index)).Name;

        internal static PurchasableBoat BoatOf(int index)
        {
            var manager = SaveLoadManager.instance;
            if (!manager || index <= 0) return null;
            var objects = manager.GetCurrentObjects();
            if (objects == null || index >= objects.Length || !objects[index]) return null;
            return objects[index].GetComponent<PurchasableBoat>();
        }

        internal static PurchasableBoat OriginalBoat(int hull) => BoatOf(hull);

        internal static int IndexOf(Component boat)
        {
            var saveable = boat ? boat.GetComponent<SaveableObject>() : null;
            return saveable ? saveable.sceneIndex : -1;
        }

        internal static ShipFacts Facts(OwnedShip ship, Shipyard here)
        {
            var facts = new ShipFacts();
            var stored = Storage.RecordOf(ship.Index);
            var transport = Transport.RecordOf(ship.Index);
            facts.HeldUp = Transport.HeldUp(transport);
            if (transport != null && Transport.HasLeft(transport))
            {
                facts.GoingTo = transport.to;
                facts.ArrivesDay = GameClock.DayOf(Transport.ExpectedArrival(transport));
                facts.UnderTow = transport.tow;
            }
            else if (transport != null && transport.tow) facts.TowTo = transport.to;
            else if (stored != null || transport != null && transport.mode == 1)
            {
                facts.StoredAt = stored != null ? stored.shipyard : transport.from;
                facts.Held = Storage.Held(stored);
                if (transport != null)
                {
                    facts.WaitingForSailors = true;
                    facts.LeavesDay = GameClock.DayOf(transport.departHour);
                }
            }
            var boat = ship.Boat;
            if (!boat || stored != null || transport != null) return facts;
            if (here) facts.InThisShipyard = Shipyards.BoatsInArea(here).Contains(boat.gameObject);
            var damage = boat.GetComponent<BoatDamage>();
            facts.Sunk = damage && damage.sunk;
            var mooring = boat.GetComponent<BoatMooringRopes>();
            if (mooring)
            {
                if (mooring.ropes != null)
                    foreach (var rope in mooring.ropes)
                        if (rope && rope.IsMoored()) { facts.RopeTied = true; break; }
                facts.AnchorSet = mooring.anchor && mooring.anchor.IsSet();
            }
            var port = Ports.Nearest(boat.transform.position);
            if (port)
            {
                facts.NearestPort = port.GetPortName();
                facts.NearestPortMiles = Miles.ExactBetween(port.transform.position, boat.transform.position);
            }
            return facts;
        }

        internal static List<KeyValuePair<OwnedShip, ShipFacts>> ListFor(string shipyard, Shipyard here)
        {
            var groups = new List<KeyValuePair<OwnedShip, ShipFacts>>[4];
            for (int i = 0; i < groups.Length; i++) groups[i] = new List<KeyValuePair<OwnedShip, ShipFacts>>();
            foreach (var ship in Owned())
            {
                if (Storage.Trading(Storage.RecordOf(ship.Index))) continue;
                var facts = Facts(ship, here);
                var where = Whereabouts.Decide(facts, shipyard);
                int group = where == Where.StoredHere || where == Where.LeavingHere ? 0
                    : where == Where.ArrivingHere ? 1 : where == Where.InShipyard ? 2 : 3;
                groups[group].Add(new KeyValuePair<OwnedShip, ShipFacts>(ship, facts));
            }
            var list = new List<KeyValuePair<OwnedShip, ShipFacts>>();
            foreach (var group in groups) list.AddRange(group);
            return list;
        }
    }

    internal static class ShipTypes
    {
        private static readonly Dictionary<int, string> ByIndex = new Dictionary<int, string>
        {
            { 10, "Dhow" }, { 20, "Sanbuq" }, { 30, "Baghlah" }, { 40, "Cog" }, { 50, "Brig" }, { 70, "Jong" }, { 80, "Junk" },
            { 90, "Kakam" }, { 144, "Happy Bay boat" }, { 153, "Clipper" }, { 160, "Sh'ba" }, { 182, "Gloriana" },
            { 187, "Chronian" }, { 192, "Caelanor" }, { 197, "Gallus" }, { 207, "Leopard" }, { 212, "Leopard rowboat" },
        };

        internal static readonly int[] VanillaHulls = { 10, 20, 30, 40, 50, 70, 80, 90 };

        internal static string Name(int index, string objectName)
        {
            string clean = Clean(objectName);
            if (clean == "DNG Cutter") return "Dinghy cutter";
            if (ByIndex.TryGetValue(index, out string name)) return name;
            return clean.Length == 0 ? "Ship" : SentenceCase(clean);
        }

        internal static string Clean(string objectName) =>
            Regex.Replace(objectName ?? "", @"\(Clone\)|\(\d+\)", "").Replace("BOAT ", "").Trim();

        private static string SentenceCase(string name) =>
            name.Length > 1 && name.ToUpperInvariant() == name ? name.Substring(0, 1) + name.Substring(1).ToLowerInvariant() : name;
    }

    internal static class ShipNames
    {
        internal const int MaxLength = 16;

        internal static bool Allowed(char c) =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
            c == ' ' || c == '\'' || c == '-' || c == '.' || c == '&';

        internal static string Clean(string typed)
        {
            if (string.IsNullOrEmpty(typed)) return "";
            var kept = new StringBuilder();
            foreach (char c in typed)
                if (Allowed(c) && kept.Length < MaxLength) kept.Append(c);
            return kept.ToString().Trim();
        }

        internal static string Default(string type, int number) => type + " #" + number;

        internal static string Typed(ShipwrightSave save, int index)
        {
            if (save?.names != null)
                foreach (var name in save.names)
                    if (name.saveIndex == index) return name.typed ?? "";
            return "";
        }

        internal static string Display(ShipwrightSave save, int index, string type, int number)
        {
            string typed = Typed(save, index);
            return typed.Length > 0 ? typed : Default(type, number);
        }

        internal static void SetTyped(ShipwrightSave save, int index, string typed)
        {
            string clean = Clean(typed);
            save.names.RemoveAll(n => n.saveIndex == index);
            if (clean.Length > 0) save.names.Add(new ShipName { saveIndex = index, typed = clean });
        }

        internal static int PeekNumber(ShipwrightSave save, string type)
        {
            var counter = save.typeNumbers.Find(c => c.type == type);
            return (counter == null || counter.last < 1 ? 1 : counter.last) + 1;
        }

        internal static int NextNumber(ShipwrightSave save, string type)
        {
            var counter = save.typeNumbers.Find(c => c.type == type);
            if (counter == null) { counter = new TypeCounter { type = type, last = 1 }; save.typeNumbers.Add(counter); }
            if (counter.last < 1) counter.last = 1;
            return ++counter.last;
        }
    }

    internal enum Where { InShipyard, StoredHere, LeavingHere, ArrivingHere, StoredElsewhere, OnTheWay, TowBooked, Sunk, Moored, Anchored, AtSea }

    internal struct ShipFacts
    {
        internal bool InThisShipyard, Sunk, RopeTied, AnchorSet, Held;
        internal string NearestPort;
        internal float NearestPortMiles;

        internal string StoredAt;
        internal bool WaitingForSailors;
        internal string GoingTo;
        internal int LeavesDay, ArrivesDay;
        internal bool UnderTow;
        internal string TowTo;
        internal bool HeldUp;
    }

    internal static class Whereabouts
    {
        internal const float MooredAtMiles = 30f, AnchoredNearMiles = 80f, AtSeaNearMiles = 1f;

        internal const string HeldUp = "held up";

        internal static Where Decide(ShipFacts f, string here)
        {
            if (f.TowTo != null) return Where.TowBooked;
            if (f.InThisShipyard) return Where.InShipyard;
            if (f.StoredAt != null && f.StoredAt == here) return f.WaitingForSailors ? Where.LeavingHere : Where.StoredHere;
            if (f.GoingTo != null && f.GoingTo == here) return Where.ArrivingHere;
            if (f.StoredAt != null) return Where.StoredElsewhere;
            if (f.GoingTo != null) return Where.OnTheWay;
            if (f.Sunk) return Where.Sunk;
            if (f.RopeTied) return Where.Moored;
            if (f.AnchorSet && f.NearestPort != null && f.NearestPortMiles <= AnchoredNearMiles) return Where.Anchored;
            return Where.AtSea;
        }

        internal static string Line(Where where, ShipFacts f)
        {
            string label = Label(where, f), value = Value(where, f);
            return value.Length == 0 ? label.TrimEnd(':') : label + " " + value;
        }

        internal static string Label(Where where, ShipFacts f)
        {
            switch (where)
            {
                case Where.InShipyard: case Where.Moored: return "Moored:";
                case Where.StoredElsewhere: return f.Held ? "Held:" : "Stored:";
                case Where.OnTheWay: return f.UnderTow ? "Under tow:" : "On the way:";
                case Where.TowBooked: return "Tow booked:";
                case Where.Sunk: return "Sunk:";
                case Where.Anchored: return "Anchored:";
                case Where.AtSea: return "At sea:";
                default: return "";
            }
        }

        internal static string Value(Where where, ShipFacts f)
        {
            switch (where)
            {
                case Where.InShipyard: return "in the shipyard";
                case Where.StoredElsewhere: return "at " + f.StoredAt;
                case Where.OnTheWay: return "to " + f.GoingTo + (f.HeldUp ? ", " + HeldUp : ", day " + f.ArrivesDay);
                case Where.TowBooked: return "to " + f.TowTo;
                case Where.Sunk: return f.NearestPort == null ? "" : "near " + f.NearestPort;
                case Where.Moored: return f.NearestPort == null ? "" : AtOrNear(f);
                case Where.Anchored: return "near " + f.NearestPort;
                case Where.AtSea:
                    if (f.NearestPort == null) return "";
                    return f.NearestPortMiles < AtSeaNearMiles ? "near " + f.NearestPort
                        : Miles.Text(f.NearestPortMiles) + " from " + f.NearestPort;
                default: return "";
            }
        }

        internal static string Note(Where where, ShipFacts f)
        {
            switch (where)
            {
                case Where.InShipyard: return "in the shipyard";
                case Where.LeavingHere: return f.HeldUp ? HeldUp : "leaves day " + f.LeavesDay;
                case Where.ArrivingHere: return f.HeldUp ? HeldUp : "arrives day " + f.ArrivesDay;
                case Where.StoredHere: return f.Held ? "held for a trader" : "";
                case Where.StoredElsewhere: return f.WaitingForSailors ? "leaves day " + f.LeavesDay : (f.Held ? "held at " : "stored at ") + f.StoredAt;
                case Where.OnTheWay: return (f.UnderTow ? "under tow to " : "to ") + f.GoingTo + (f.HeldUp ? ", " + HeldUp : "");
                case Where.TowBooked: return "tow to " + f.TowTo;
                case Where.Sunk: return "sunk";
                case Where.Moored: return f.NearestPort == null ? "moored" : AtOrNear(f);
                case Where.Anchored: return "near " + f.NearestPort;
                case Where.AtSea: return "at sea";
                default: return "";
            }
        }

        private static string AtOrNear(ShipFacts f) => (f.NearestPortMiles <= MooredAtMiles ? "at " : "near ") + f.NearestPort;
    }

    internal static class Status
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        internal static void Write()
        {
            try
            {
                var text = new StringBuilder();
                text.AppendLine("Shipwright status, day " + GameClock.Day + " (absolute hour " + GameClock.Hours.ToString("0.0", Invariant) + ")");
                if (State.Off) text.AppendLine("  OFF for this save: its Shipwright data is newer or unreadable (see the error logged when it loaded)");
                text.Append("  rates:");
                for (int i = 0; i < 4; i++) text.Append(' ').Append(Money.Short[i]).Append(' ').Append(Money.Rate(i).ToString("0.####", Invariant));
                text.Append("; fee factors:");
                for (int i = 0; i < 3; i++) text.Append(' ').Append(Storage.RegionNames[i]).Append(' ').Append(Storage.FeeFactor(i).ToString("0.####", Invariant));
                text.AppendLine();
                var rented = new List<PurchasableBoat>();
                Wharves.Refresh();
                FleetKeeping.Check();
                var ships = Ships.Owned(rented);
                WriteShipyards(text, ships);
                WriteShips(text, ships, rented);
                Log.Info(text.ToString().TrimEnd());
                Notify.Show("Shipwright status\nwritten to the log.");
            }
            catch (Exception e) { Log.Error("Status failed: " + e); }
        }

        private static void WriteShipyards(StringBuilder text, List<OwnedShip> ships)
        {
            var loaded = Shipyards.Loaded();
            foreach (var info in Shipyards.Table)
            {
                text.Append("  shipyard ").Append(info.Name).Append(", ").Append(Money.Names[info.Currency]);
                if (!Shipyards.Present(info)) { text.AppendLine(info.Wharf ? ": a trade office's wharf (EconomyOverhaul), not standing" : ": needs Old Chronian, not installed"); continue; }
                Shipyard live = null;
                foreach (var yard in loaded)
                    if (Shipyards.InfoOf(yard) == info) { live = yard; break; }
                if (!live) { text.AppendLine(": not loaded"); continue; }
                text.Append(": loaded");
                if (live.region != info.Currency) text.Append(", but its currency index is ").Append(live.region);
                var inArea = new List<string>();
                foreach (var boat in Shipyards.BoatsInArea(live))
                    if (boat) inArea.Add(NameOf(boat, ships));
                text.Append(", in its area: ").AppendLine(inArea.Count == 0 ? "none" : string.Join(", ", inArea.ToArray()));
            }
            foreach (var yard in loaded)
                if (Shipyards.InfoOf(yard) == null)
                    text.Append("  a shipyard Shipwright doesn't serve: ").Append(yard.name).Append(", near ").AppendLine(Shipyards.PortOf(yard) ?? "no port");
        }

        private static void WriteShips(StringBuilder text, List<OwnedShip> ships, List<PurchasableBoat> rented)
        {
            text.AppendLine("  ships you own: " + ships.Count);
            foreach (var ship in ships)
            {
                var facts = Ships.Facts(ship, null);
                var where = Whereabouts.Decide(facts, null);
                text.Append("    ").Append(ship.Name).Append(" (save index ").Append(ship.Index).Append(", ").Append(ship.Boat ? ship.Boat.name : "not built yet").Append("): ")
                    .Append(Whereabouts.Line(where, facts)).Append(" [row note \"").Append(Whereabouts.Note(where, facts)).Append("\"");
                if (facts.NearestPort != null)
                    text.Append("; ").Append(facts.NearestPort).Append(' ').Append(facts.NearestPortMiles.ToString("0.0", Invariant)).Append(" miles");
                if (facts.RopeTied) text.Append("; rope tied");
                if (facts.AnchorSet) text.Append("; anchor set");
                text.Append(']');
                if (Compat.EconomyOverhaul.IsPledged(ship.Index)) text.Append(", pledged for a bottomry loan");
                var record = Storage.RecordOf(ship.Index);
                if (Storage.Trading(record))
                    text.Append(", trading in EconomyOverhaul's fleet as trader ").Append(record.fleetTrader).Append(" (kept stored, off the ship list; its fleet reads ")
                        .Append(Compat.EconomyOverhaul.FleetKept(ship.Index)).Append(')');
                if (Storage.Held(record))
                    text.Append(", held for EconomyOverhaul's trader ").Append(record.heldFor).Append(" (its fee paid; its fleet reads ")
                        .Append(Compat.EconomyOverhaul.FleetMoving(ship.Index)).Append(')');
                int cargo = record != null ? record.cargoUnits : Storage.CargoValue(ship.Index);
                int units = record != null ? Fees.StorageUnits(record.feeUnits, cargo) : Fees.StorageUnits(Fees.DailyUnits(ship.Price), cargo);
                int region = record != null ? Storage.FleetRegion(Shipyards.ByName(record.shipyard)) : -1;
                text.Append("; cargo worth ").Append(cargo).Append(" units");
                if (record != null && Fees.FreeStorage(record.shipyard)) { text.AppendLine("; storage free at " + record.shipyard + "'s wharf (" + units + " units a day elsewhere)"); continue; }
                text.Append("; storage ").Append(units).Append(" units a day = ");
                for (int i = 0; i < 3; i++)
                    text.Append(i > 0 ? ", " : "").Append(Fees.Coins(units, Money.Rate(i) * Storage.FeeFactor(record != null ? region : i))).Append(' ').Append(Money.Short[i]);
                text.AppendLine();
            }
            foreach (var boat in rented)
                text.Append("    not listed, rented from EconomyOverhaul: ").AppendLine(boat.name);
        }

        private static string NameOf(GameObject boat, List<OwnedShip> ships)
        {
            foreach (var ship in ships)
                if (ship.Boat && ship.Boat.gameObject == boat) return ship.Name;
            return boat.name + " (not yours)";
        }
    }

    [Serializable]
    public sealed class ShipwrightSave
    {
        public int version = SaveCodec.CurrentVersion;
        public int nextCopy = 1;
        public int parkingField;
        public List<TypeCounter> typeNumbers = new List<TypeCounter>();
        public List<ShipName> names = new List<ShipName>();
        public List<StoredShip> stored = new List<StoredShip>();
        public List<TransportRecord> transports = new List<TransportRecord>();
        public List<CopyRecord> copies = new List<CopyRecord>();
        public List<OrderRecord> orders = new List<OrderRecord>();
        public List<PlateRecord> plates = new List<PlateRecord>();
        public int visitedRegions;
        public List<TurnCircleRecord> turnCircles = new List<TurnCircleRecord>();
        public List<CacheFrame> cacheFrames = new List<CacheFrame>();
        public bool cacheFramesKept;
    }

    [Serializable]
    public sealed class CacheFrame
    {
        public int saveIndex;
        public bool known;
        public float x, y, z, w = 1f;
    }

    [Serializable]
    public sealed class TurnCircleRecord
    {
        public string hull = "";
        public float[] toward = new float[0], away = new float[0];
    }

    [Serializable]
    public sealed class TypeCounter
    {
        public string type = "";
        public int last;
    }

    [Serializable]
    public sealed class ShipName
    {
        public int saveIndex;
        public string typed = "";
    }

    [Serializable]
    public sealed class StoredShip
    {
        public int saveIndex;
        public string shipyard = "";
        public int slot = -1;
        public int dayStored;
        public float lengthM;
        public int feeUnits;
        public int cargoUnits;
        public float massLb, cargoLb;
        public int fleetTrader;
        public int heldFor;
    }

    [Serializable]
    public sealed class TransportRecord
    {
        public int saveIndex;
        public string from = "", to = "", orderedAt = "";
        public double bookedHour, departHour, arriveHour;
        public bool tow;
        public int currency, tugMiles, towMiles, tugFee, towFee, cargoUnits;
        public float lengthM, atX, atZ, massLb, cargoLb;
        public double reachHour, pickupHour = -1, nearHour = -1;
        public bool reachedTold, cratesTold;
        public int cratesTaken;
        public int mode, phase;
        public double storeHour = -1;
        public int feeUnits;
        public SailingJob job;
        public double goingOnHour = -1, paperHour = -1;
    }

    [Serializable]
    public sealed class SailingJob
    {
        public string jobId = "", vesselName = "", rig = "";
        public float[] routeX = new float[0], routeZ = new float[0];
        public int waypoint = 1, tack, revision;
        public bool departureComplete;
        public bool unberthing;
        public bool toBerth;
        public double[] progressState;
        public float deployment = 1, savedSpeed, referenceWind;
        public string[] bodyPaths;
        public bool[] bodyKinematic;
        public float destinationX, destinationZ, dockHeading;
        public bool berthKnown;
        public int dockingPhase;
        public double done, clockHour, speed, length;
        public bool onPaper;
        public bool leftOrigin;
        public bool towedOut;
        public bool anchorKnown;
        public float anchorX, anchorZ;
        public int anchorStage;
#if SAILING
        public string voyage = "";
#endif
    }

    [Serializable]
    public sealed class CopyRecord
    {
        public int k;
        public int hull;
        public int number;
        public bool spawned;
        public string objects = "";
        public string items = "";
    }

    [Serializable]
    public sealed class OrderRecord
    {
        public string shipyard = "";
        public int hull;
        public string typed = "";
        public int orderedDay;
        public int feePaid;
        public int currency;
        public int[] delivered = new int[6];
        public double readyHour = -1;
    }

    [Serializable]
    public sealed class PlateRecord
    {
        public int instanceId;
        public string style = "", name = "", font = "";
        public int size = 10;
        public int shipIndex;
        public float scale = 1f;
    }

    internal static class SaveCodec
    {
        internal const int CurrentVersion = 1;

        internal enum Kind { None, Readable, Newer, Unreadable }

        private static readonly Regex VersionField = new Regex("\"version\"\\s*:\\s*(-?\\d+)");

        internal static int PeekVersion(string json)
        {
            if (string.IsNullOrEmpty(json)) return -1;
            var match = VersionField.Match(json);
            return match.Success && int.TryParse(match.Groups[1].Value, out int version) ? version : -1;
        }

        internal static Kind Classify(string json)
        {
            if (string.IsNullOrEmpty(json)) return Kind.None;
            int version = PeekVersion(json);
            if (version > CurrentVersion) return Kind.Newer;
            return version >= 1 ? Kind.Readable : Kind.Unreadable;
        }

        internal static ShipwrightSave Normalize(ShipwrightSave save)
        {
            if (save == null) return new ShipwrightSave();
            var names = new List<ShipName>();
            foreach (var name in save.names ?? new List<ShipName>())
            {
                if (name == null || name.saveIndex <= 0 || string.IsNullOrEmpty(name.typed)) continue;
                names.RemoveAll(n => n.saveIndex == name.saveIndex);
                names.Add(name);
            }
            save.names = names;
            var counters = new List<TypeCounter>();
            foreach (var counter in save.typeNumbers ?? new List<TypeCounter>())
            {
                if (counter == null || string.IsNullOrEmpty(counter.type)) continue;
                var same = counters.Find(c => c.type == counter.type);
                if (same == null) counters.Add(counter);
                else same.last = Math.Max(same.last, counter.last);
            }
            save.typeNumbers = counters;
            save.stored = Unique(save.stored, s => s != null && s.saveIndex > 0 && !string.IsNullOrEmpty(s.shipyard), s => s.saveIndex);
            save.transports = Unique(save.transports, t => t != null && t.saveIndex > 0 && !string.IsNullOrEmpty(t.to), t => t.saveIndex);
            save.copies = Unique(save.copies, c => c != null && c.k > 0, c => c.k);
            save.orders = Unique(save.orders, o => o != null && !string.IsNullOrEmpty(o.shipyard) && o.hull > 0, o => o.shipyard);
            save.plates = Unique(save.plates, p => p != null && p.instanceId != 0, p => p.instanceId);
            foreach (var order in save.orders)
                if (order.delivered == null || order.delivered.Length != 6) order.delivered = Resize(order.delivered, 6);
            foreach (var copy in save.copies)
                if (copy.k >= save.nextCopy) save.nextCopy = copy.k + 1;
            if (save.nextCopy < 1) save.nextCopy = 1;
            if (save.parkingField != 0 && save.parkingField != 1) save.parkingField = 0;
            save.visitedRegions &= PlateRegions.AllRegions;
            foreach (var transport in save.transports)
            {
                if (transport.mode != 1 || transport.job == null) { transport.mode = 0; transport.job = null; transport.phase = 0; continue; }
                if (transport.phase < 0 || transport.phase > 2) transport.phase = 0;
            }
            save.turnCircles = Unique(save.turnCircles, c => c != null && !string.IsNullOrEmpty(c.hull), c => c.hull);
            foreach (var circle in save.turnCircles) { circle.toward = circle.toward ?? new float[0]; circle.away = circle.away ?? new float[0]; }
            save.cacheFrames = Unique(save.cacheFrames, f => f != null && f.saveIndex > 0, f => f.saveIndex);
            return save;
        }

        private static List<T> Unique<T, TKey>(List<T> list, Predicate<T> valid, Func<T, TKey> key)
        {
            var kept = new List<T>();
            if (list == null) return kept;
            foreach (var item in list)
            {
                if (!valid(item)) continue;
                TKey id = key(item);
                kept.RemoveAll(x => EqualityComparer<TKey>.Default.Equals(key(x), id));
                kept.Add(item);
            }
            return kept;
        }

        private static int[] Resize(int[] values, int length)
        {
            var resized = new int[length];
            if (values != null) Array.Copy(values, resized, Math.Min(values.Length, length));
            return resized;
        }
    }

    internal static class State
    {
        internal const string Key = Plugin.Guid;
        internal static ShipwrightSave Save = new ShipwrightSave();
        internal static bool Off { get; private set; }
        internal static string Kept { get; private set; }

        internal static void Reset() { Save = new ShipwrightSave(); Off = false; Kept = null; }

        internal static void TurnOff(string json, string why)
        {
            Save = new ShipwrightSave(); Off = true; Kept = json;
            Log.Error(why + " Shipwright is off for this save, and keeps its data as it is.");
        }
    }

    [HarmonyPatch(typeof(SaveLoadManager), nameof(SaveLoadManager.SaveModData))]
    internal static class SaveModDataPatch
    {
        private static void Postfix()
        {
            try
            {
                if (State.Off)
                {
                    if (State.Kept != null) GameState.modData[State.Key] = State.Kept;
                    return;
                }
                State.Save.version = SaveCodec.CurrentVersion;
                State.Save.cacheFramesKept = true;
                Sailing.Voyages.CaptureForSave();
                State.Save.turnCircles = Sailing.TurnCircle.Capture();
                CopyEngine.CaptureForSave();
                string json = SaveJson.Write(State.Save);
                GameState.modData[State.Key] = json;
                Log.Debug("saved (data version " + State.Save.version + ", " + State.Save.names.Count + " typed names)");
            }
            catch (Exception e) { Log.Error("Saving Shipwright's data failed: " + e); }
        }
    }

    [HarmonyPatch(typeof(SaveLoadManager), nameof(SaveLoadManager.LoadGame))]
    internal static class LoadGamePatch
    {
        private static void Prefix()
        {
            Sailing.Voyages.Reset();
            State.Reset();
            Sailing.TurnCircle.Reset();
            GameState.modData?.Remove(State.Key);
        }
    }

    [HarmonyPatch(typeof(SaveLoadManager), nameof(SaveLoadManager.LoadModData))]
    internal static class LoadModDataPatch
    {
        private static void Postfix()
        {
            if (!Read()) return;
            Run("restoring copies", CopyEngine.RestoreAll);
            Run("transport arrivals", () => Transport.Tick(true));
            Run("order completions", () => Orders.Tick(true));
            Run("sailing voyages", Sailing.Voyages.AfterLoad);
            Run("trade fleet originals", FleetKeeping.Check);
            if (Log.Verbose) Run("crate check", () => Plugin.Instance.StartCoroutine(Storage.LogCratesAfterLoad()));
        }

        private static bool Read()
        {
            State.Reset();
            string json = null;
            GameState.modData?.TryGetValue(State.Key, out json);
            switch (SaveCodec.Classify(json))
            {
                case SaveCodec.Kind.None:
                    Log.Info("loaded: this save has no Shipwright data yet");
                    return false;
                case SaveCodec.Kind.Newer:
                    State.TurnOff(json, "This save's Shipwright data is version " + SaveCodec.PeekVersion(json) + ", made by a newer build; this build reads up to version " + SaveCodec.CurrentVersion + ".");
                    return false;
                case SaveCodec.Kind.Unreadable:
                    State.TurnOff(json, "This save's Shipwright data has no version.");
                    return false;
            }
            try
            {
                var save = SaveJson.Read<ShipwrightSave>(json);
                if (save == null) { State.TurnOff(json, "This save's Shipwright data could not be read."); return false; }
                State.Save = SaveCodec.Normalize(save);
                if (!State.Save.cacheFramesKept)
                {
                    int unknown = CacheFrames.FromOlderSave();
                    State.Save.cacheFramesKept = true;
                    if (unknown > 0) Log.Info("Packed items: this save is from before their rotation was kept; " + unknown + " packed ship(s) bring their items back as before.");
                }
                Sailing.TurnCircle.Restore(State.Save.turnCircles);
                Log.Info("loaded (data version " + SaveCodec.PeekVersion(json) + ": " + State.Save.stored.Count + " stored, " +
                    State.Save.transports.Count + " in transport, " + State.Save.copies.Count + " copies, " + State.Save.orders.Count + " orders, " +
                    State.Save.plates.Count + " plates, " + State.Save.names.Count + " typed names, " + State.Save.turnCircles.Count + " turning circles)");
                return true;
            }
            catch (Exception e) { State.TurnOff(json, "This save's Shipwright data could not be read (" + e.Message + ")."); return false; }
        }

        private static void Run(string what, Action step)
        {
            try { step(); }
            catch (Exception e) { Log.Error("After loading, " + what + " failed: " + e); }
        }
    }

    [HarmonyPatch(typeof(StartMenu), "StartNewGame")]
    internal static class NewGamePatch
    {
        private static void Postfix()
        {
            Sailing.Voyages.Reset();
            State.Reset();
            Sailing.TurnCircle.Reset();
            GameState.modData?.Remove(State.Key);
            Log.Info("new game: reset");
        }
    }

    internal static class SaveJson
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        internal static string Write(object value)
        {
            var text = new StringBuilder();
            WriteValue(text, value);
            return text.ToString();
        }

        private static void WriteValue(StringBuilder text, object value)
        {
            switch (value)
            {
                case null: text.Append("null"); return;
                case string s: WriteString(text, s); return;
                case bool b: text.Append(b ? "true" : "false"); return;
                case int i: text.Append(i.ToString(Invariant)); return;
                case long l: text.Append(l.ToString(Invariant)); return;
                case float f: text.Append(float.IsNaN(f) || float.IsInfinity(f) ? "0" : f.ToString("R", Invariant)); return;
                case double d: text.Append(double.IsNaN(d) || double.IsInfinity(d) ? "0" : d.ToString("R", Invariant)); return;
                case IList list:
                    text.Append('[');
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (i > 0) text.Append(',');
                        WriteValue(text, list[i]);
                    }
                    text.Append(']');
                    return;
            }
            text.Append('{');
            bool first = true;
            foreach (var field in Fields(value.GetType()))
            {
                if (!first) text.Append(',');
                first = false;
                WriteString(text, field.Name);
                text.Append(':');
                WriteValue(text, field.GetValue(value));
            }
            text.Append('}');
        }

        private static void WriteString(StringBuilder text, string s)
        {
            text.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': text.Append("\\\""); break;
                    case '\\': text.Append("\\\\"); break;
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    case '\t': text.Append("\\t"); break;
                    default:
                        if (c < ' ') text.Append("\\u").Append(((int)c).ToString("x4", Invariant));
                        else text.Append(c);
                        break;
                }
            }
            text.Append('"');
        }

        private static IEnumerable<FieldInfo> Fields(Type type) =>
            type.GetFields(BindingFlags.Public | BindingFlags.Instance).Where(f => !f.IsInitOnly && !f.IsNotSerialized).OrderBy(f => f.MetadataToken);

        internal static T Read<T>(string json) where T : class
        {
            var parser = new Parser(json ?? "");
            object node = parser.Document();
            return (T)Convert(node, typeof(T));
        }

        private sealed class Number
        {
            internal readonly string Text;
            internal Number(string text) { Text = text; }
        }

        private static object Convert(object node, Type type)
        {
            if (node == null) return type.IsValueType ? Activator.CreateInstance(type) : null;
            if (type == typeof(string)) return node as string;
            if (type == typeof(bool)) return node is bool b && b;
            if (type == typeof(int)) return (int)Math.Round(ToDouble(node));
            if (type == typeof(long)) return (long)Math.Round(ToDouble(node));
            if (type == typeof(float)) return (float)ToDouble(node);
            if (type == typeof(double)) return ToDouble(node);
            if (type.IsArray)
            {
                var items = node as List<object> ?? new List<object>();
                var element = type.GetElementType();
                var array = Array.CreateInstance(element, items.Count);
                for (int i = 0; i < items.Count; i++) array.SetValue(Convert(items[i], element), i);
                return array;
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                var element = type.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(type);
                foreach (var item in node as List<object> ?? new List<object>()) list.Add(Convert(item, element));
                return list;
            }
            if (!(node is Dictionary<string, object> map)) return type.IsValueType ? Activator.CreateInstance(type) : null;
            object record = Activator.CreateInstance(type);
            foreach (var field in Fields(type))
                if (map.TryGetValue(field.Name, out var child)) field.SetValue(record, Convert(child, field.FieldType));
            return record;
        }

        private static double ToDouble(object node)
        {
            if (node is Number n && double.TryParse(n.Text, NumberStyles.Float, Invariant, out double d)) return d;
            if (node is bool b) return b ? 1 : 0;
            return 0;
        }

        private sealed class Parser
        {
            private readonly string s;
            private int i;

            internal Parser(string text) { s = text; }

            internal object Document()
            {
                object value = Value();
                Space();
                if (i != s.Length) throw Bad("text after the end");
                return value;
            }

            private object Value()
            {
                Space();
                if (i >= s.Length) throw Bad("the text ends early");
                char c = s[i];
                if (c == '{') return Object();
                if (c == '[') return Array();
                if (c == '"') return String();
                if (c == 't') return Word("true", true);
                if (c == 'f') return Word("false", false);
                if (c == 'n') return Word("null", null);
                if (c == '-' || char.IsDigit(c)) return NumberText();
                throw Bad("unexpected '" + c + "'");
            }

            private Dictionary<string, object> Object()
            {
                var map = new Dictionary<string, object>();
                i++;
                Space();
                if (Peek('}')) { i++; return map; }
                while (true)
                {
                    Space();
                    if (!Peek('"')) throw Bad("a name was expected");
                    string name = String();
                    Space();
                    Expect(':');
                    map[name] = Value();
                    Space();
                    if (Peek(',')) { i++; continue; }
                    Expect('}');
                    return map;
                }
            }

            private List<object> Array()
            {
                var list = new List<object>();
                i++;
                Space();
                if (Peek(']')) { i++; return list; }
                while (true)
                {
                    list.Add(Value());
                    Space();
                    if (Peek(',')) { i++; continue; }
                    Expect(']');
                    return list;
                }
            }

            private string String()
            {
                i++;
                var text = new StringBuilder();
                while (true)
                {
                    if (i >= s.Length) throw Bad("a text isn't closed");
                    char c = s[i++];
                    if (c == '"') return text.ToString();
                    if (c != '\\') { text.Append(c); continue; }
                    if (i >= s.Length) throw Bad("a text isn't closed");
                    char e = s[i++];
                    switch (e)
                    {
                        case '"': text.Append('"'); break;
                        case '\\': text.Append('\\'); break;
                        case '/': text.Append('/'); break;
                        case 'b': text.Append('\b'); break;
                        case 'f': text.Append('\f'); break;
                        case 'n': text.Append('\n'); break;
                        case 'r': text.Append('\r'); break;
                        case 't': text.Append('\t'); break;
                        case 'u':
                            if (i + 4 > s.Length || !int.TryParse(s.Substring(i, 4), NumberStyles.HexNumber, Invariant, out int code)) throw Bad("a bad \\u escape");
                            text.Append((char)code);
                            i += 4;
                            break;
                        default: throw Bad("a bad escape \\" + e);
                    }
                }
            }

            private Number NumberText()
            {
                int start = i;
                if (Peek('-')) i++;
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.' || s[i] == 'e' || s[i] == 'E' || s[i] == '+' || s[i] == '-')) i++;
                string text = s.Substring(start, i - start);
                if (!double.TryParse(text, NumberStyles.Float, Invariant, out _)) throw Bad("a bad number " + text);
                return new Number(text);
            }

            private object Word(string word, object value)
            {
                if (string.CompareOrdinal(s, i, word, 0, word.Length) != 0) throw Bad("unexpected text");
                i += word.Length;
                return value;
            }

            private void Space()
            {
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            }

            private bool Peek(char c) => i < s.Length && s[i] == c;

            private void Expect(char c)
            {
                Space();
                if (!Peek(c)) throw Bad("'" + c + "' was expected");
                i++;
            }

            private FormatException Bad(string why) => new FormatException("Shipwright's data: " + why + " at character " + i + ".");
        }
    }

    internal static class Documents
    {
        internal static bool Serves(ShipyardDocuments documents) =>
            documents && documents.shipyard && !State.Off && !GameState.currentShipyard && Shipyards.InfoOf(documents.shipyard) != null;
    }

    [HarmonyPatch(typeof(ShipyardDocuments), nameof(ShipyardDocuments.OnActivate))]
    internal static class DocumentsActivatePatch
    {
        private static bool Prefix(ShipyardDocuments __instance)
        {
            if (Board.ResumeFromPreview(__instance)) return false;
            if (!Documents.Serves(__instance)) return true;
            int count = __instance.shipyard.GetBoatsInTriggerCount();
            if (count == 1)
            {
                string refusal = Sailing.Voyages.ReleaseRefusal(Shipyards.InfoOf(__instance.shipyard));
                if (refusal == null) return true;
                Notify.Show(refusal);
                return false;
            }
            if (count != 0) return true;
            Board.Open(__instance);
            return false;
        }
    }

    [HarmonyPatch(typeof(GoPointerButton), nameof(GoPointerButton.OnAltActivate), new Type[0])]
    internal static class DocumentsAltActivatePatch
    {
        private static bool Prefix(GoPointerButton __instance)
        {
            if (!(__instance is ShipyardDocuments documents)) return true;
            if (Board.ResumeFromPreview(documents)) return false;
            if (!Documents.Serves(documents)) return true;
            Board.Open(documents);
            return false;
        }
    }

    [HarmonyPatch(typeof(ShipyardDocuments), "UpdateLookText")]
    internal static class DocumentsLookTextPatch
    {
        private static void Postfix(ShipyardDocuments __instance)
        {
            PlateRegions.Visit(__instance.shipyard);
            if (!Documents.Serves(__instance)) return;
            int count = __instance.shipyard.GetBoatsInTriggerCount();
            __instance.lookText = count < 1 ? "shipwright board"
                : count > 1 ? "(too many boats in the shipyard area)\n(R) shipwright" : "enter shipyard\n(R) shipwright";
        }
    }

    internal enum BoardTab { Order, Ships }

    internal enum BoardList { Hulls, Ships, Destinations, Styles }

    internal sealed class BoardItem
    {
        internal string Text;
        internal Material Plate;
        internal Action Clicked;
    }

    internal sealed partial class Board : MonoBehaviour
    {
        internal static Board Instance;
        private static BoardParts parts;

        private Shipyard yard;
        private ShipyardInfo info;
        private Transform documents;
        private BoardPage page;
        private readonly List<BoardItem> items = new List<BoardItem>();
        private int picked = -1;
        private int listPage;
        private bool rebuildingPlatePage;
        private int rowsShown = BoardParts.PagedRows;
        private Action view;
        private TextMesh title, hint;
        private MeshRenderer nameField;
        private Func<string> titleText;

        internal const string HintText = "Click the name to change it, up to 16 characters.";

        internal static bool IsOpen => Instance && Instance.gameObject.activeSelf;

        internal static void Open(ShipyardDocuments documents)
        {
            var yard = documents ? documents.shipyard : null;
            Wharves.Refresh();
            FleetKeeping.Check();
            var info = Shipyards.InfoOf(yard);
            if (info == null || !Shipyards.Present(info) || IsOpen) return;
            if (parts == null || !parts.Alive)
            {
                parts = BoardParts.Build();
                if (parts == null) return;
                Instance = parts.Root.AddComponent<Board>();
                Instance.page = new BoardPage(parts);
            }
            Instance.Show(documents, yard, info);
        }

        private void Show(ShipyardDocuments documents, Shipyard yard, ShipyardInfo info)
        {
            this.documents = documents.transform;
            this.yard = yard;
            this.info = info;
            PlateRegions.Visit(yard);
            confirmCancel = false;
            GameState.inPortMissionList = true;
            MouseLook.ToggleMouseLookAndCursor(false);
            gameObject.SetActive(true);
            if (UISoundPlayer.instance) UISoundPlayer.instance.PlayOpenSound();
            ShowShips(-1);
        }

        internal static void Close(bool vanillaClosed = false)
        {
            if (!IsOpen) return;
            NameEditor.Commit();
            Instance.EndPreview(false);
            Instance.gameObject.SetActive(false);
            Instance.page.Clear();
            Instance.view = null;
            PlatePreview.Release();
            if (!vanillaClosed)
            {
                GameState.inPortMissionList = false;
                if (GameState.inCursorMenu) MouseLook.ToggleMouseLookAndCursor(true);
                if (UISoundPlayer.instance) UISoundPlayer.instance.PlayCloseSound();
            }
            GameAccess.ForgetMissionUI();
        }

        private void Update()
        {
            if (!documents || !Refs.observerMirror || GameState.sleeping || GameState.currentlyLoading
                || Vector3.Distance(documents.position, Refs.observerMirror.transform.position) > 4f)
            {
                Close();
                return;
            }
            KeepReminder();
            NameEditor.Update();
        }

        internal void Refresh() => view?.Invoke();

        private void SetTabs(BoardTab active)
        {
            bool builds = info.Builds.Length > 0;
            parts.OrderTab.Root.SetActive(builds);
            SetTab(parts.OrderTab, "order", new Vector3(0f, 0.022f, 0.004f), active == BoardTab.Order, () => { confirmCancel = false; ShowOrders(-1); });
            SetTab(parts.ShipsTab, "ship list", new Vector3(0.008f, 0.026f, 0.004f), active == BoardTab.Ships, () => ShowShips(-1));
        }

        private static void SetTab(BoardRow row, string text, Vector3 position, bool active, Action clicked)
        {
            row.Text.text = text;
            row.Text.transform.localPosition = position;
            row.Text.transform.localScale = new Vector3(0.008736f, 0.009672f, 0.0124f);
            row.Plate.sharedMaterial = active ? parts.Lit : parts.Dark;
            row.Button.Clicked = clicked;
        }

        private void ShowList(BoardList kind, int selected, bool paging, string back, Action backClicked)
        {
            picked = selected;
            rowsShown = kind == BoardList.Styles && !paging ? parts.Rows.Length : BoardParts.PagedRows;
            int pages = Math.Max(1, (items.Count + BoardParts.PagedRows - 1) / BoardParts.PagedRows);
            if (!paging) listPage = 0;
            else if (selected >= 0) listPage = selected / BoardParts.PagedRows;
            listPage = Mathf.Clamp(listPage, 0, pages - 1);
            DrawRows();
            parts.Next.Root.SetActive(paging);
            parts.Previous.Root.SetActive(paging);
            parts.PageCount.gameObject.SetActive(paging);
            if (paging)
            {
                parts.PageCount.text = (listPage + 1) + " / " + pages;
                parts.Next.Button.Clicked = () => TurnPage(1, pages);
                parts.Previous.Button.Clicked = () => TurnPage(-1, pages);
            }
            parts.Back.Text.text = back;
            parts.Back.Button.Clicked = backClicked;
        }

        private void DrawRows()
        {
            for (int i = 0; i < parts.Rows.Length; i++)
            {
                var row = parts.Rows[i];
                int index = listPage * rowsShown + i;
                if (i >= rowsShown || index >= items.Count) { row.Root.SetActive(false); continue; }
                var item = items[index];
                row.Root.SetActive(true);
                TextFit.Fit(row, item.Text);
                row.Plate.sharedMaterial = index == picked ? parts.Medium : item.Plate ?? parts.Lit;
                row.Button.Clicked = item.Clicked;
            }
        }

        private void TurnPage(int step, int pages)
        {
            int next = Mathf.Clamp(listPage + step, 0, pages - 1);
            if (next == listPage) return;
            listPage = next;
            parts.PageCount.text = (listPage + 1) + " / " + pages;
            if (UISoundPlayer.instance) UISoundPlayer.instance.PlayParchmentSound();
            DrawRows();
        }

        private void BeginPage(Action redraw)
        {
            EndPreview(true);
            NameEditor.Cancel();
            page.Clear();
            title = null;
            hint = null;
            nameField = null;
            titleText = null;
            view = redraw;
        }

        private void NameTitle(Func<string> shown, Func<string> typed, Action<string> save)
        {
            titleText = shown;
            nameField = page.NameField(() =>
            {
                if (NameEditor.Typing) return;
                NameEditor.Begin(typed(), name => { save(name); Refresh(); }, RedrawTitle);
            });
            nameField.enabled = false;
            title = page.Title(shown(), true);
            hint = page.Hint(HintText);
        }

        private void RedrawTitle()
        {
            if (!title) return;
            bool typing = NameEditor.Typing;
            title.text = typing ? NameEditor.Shown : titleText();
            if (nameField) nameField.enabled = typing;
            if (hint) hint.text = typing ? "Enter saves, Esc cancels" : HintText;
        }

        [HarmonyPatch(typeof(MissionListUI), nameof(MissionListUI.DisablePortMissionUI))]
        internal static class VanillaClosePatch
        {
            private static void Postfix() { if (IsOpen) Close(vanillaClosed: !GameState.inPortMissionList); }
        }

        [HarmonyPatch(typeof(SaveLoadManager), nameof(SaveLoadManager.LoadGame))]
        internal static class LoadClosePatch
        {
            private static void Prefix()
            {
                Close();
                pendingNames.Clear();
            }
        }
    }

    internal sealed partial class BoardPage
    {
        internal static readonly Vector3 TitleScale = new Vector3(0.011122f, 0.013731f, 0.013731f);
        internal static readonly Vector3 LabelScale = new Vector3(0.008414f, 0.010388f, 0.010388f);
        internal static readonly Vector3 ValueScale = new Vector3(0.010388f, 0.010388f, 0.010388f);
        internal static readonly Vector3 SmallScale = new Vector3(0.0068f, 0.0085f, 0.0085f);
        internal static readonly Vector3 LineScale = new Vector3(0.009349f, 0.010388f, 0.010388f);
        internal static readonly Vector3 PriceLabelScale = new Vector3(0.0093f, 0.0104f, 0.0104f);
        internal static readonly Vector3 PriceScale = new Vector3(0.0125f, 0.0125f, 0.0125f);

        internal const float Left = 0.676f, Right = -0.08f, TableAmount = -0.62f, Centre = -0.306f;
        internal static readonly Vector3 TitleHint = new Vector3(0f, 0.892f, 0.621f);
        internal static readonly Vector3 TitlePlain = new Vector3(0f, 0.851f, 0.621f);
        internal static readonly Vector3 HintPosition = new Vector3(0f, 0.76f, 0.648f);
        internal static readonly Vector3 ButtonSpot = new Vector3(-0.433f, -0.602f, 0.639f);

        internal const int AnchorMiddleLeft = 3, AnchorMiddleCenter = 4, AnchorMiddleRight = 5;
        internal const int AlignLeft = 0, AlignCenter = 1, AlignRight = 2;

        private readonly BoardParts parts;
        private readonly List<Material> materials = new List<Material>();

        internal BoardPage(BoardParts parts) { this.parts = parts; }

        internal void Clear()
        {
            foreach (Transform child in parts.PageRoot)
            {
                child.gameObject.SetActive(false);
                Object.Destroy(child.gameObject);
            }
            foreach (var material in materials) if (material) Object.Destroy(material);
            materials.Clear();
        }

        internal TextMesh Text(GameObject proto, string text, Vector3 position, Vector3 scale, int anchor, int alignment)
        {
            var go = Object.Instantiate(proto, parts.PageRoot, false);
            go.transform.localPosition = position;
            go.transform.localScale = scale;
            var mesh = go.GetComponent<TextMesh>();
            mesh.text = text ?? "";
            mesh.anchor = (TextAnchor)anchor;
            mesh.alignment = (TextAlignment)alignment;
            go.SetActive(true);
            return mesh;
        }

        internal TextMesh Title(string text, bool hint) =>
            Text(parts.Title, text, hint ? TitleHint : TitlePlain, TitleScale, AnchorMiddleCenter, AlignCenter);

        internal TextMesh Hint(string text) =>
            Text(parts.Label, text, HintPosition, new Vector3(0.0068f, 0.0085f, 0.0085f), AnchorMiddleCenter, AlignCenter);

        internal void Block(float x, float y, string label, string value, string note = null)
        {
            Text(parts.Label, label, new Vector3(x, y, 0.648f), LabelScale, AnchorMiddleLeft, AlignLeft);
            if (value != null) Text(parts.Value, value, new Vector3(x, y - 0.076f, 0.648f), ValueScale, AnchorMiddleLeft, AlignLeft);
            if (note != null) Text(parts.Label, note, new Vector3(x, y - 0.15f, 0.648f), SmallScale, AnchorMiddleLeft, AlignLeft);
        }

        internal TextMesh Small(string text, float x, float y, int anchor = AnchorMiddleLeft, int alignment = AlignLeft) =>
            Text(parts.Label, text, new Vector3(x, y, 0.648f), SmallScale, anchor, alignment);

        internal TextMesh Line(int index, string text) =>
            Text(parts.Note, text, new Vector3(Left, -0.473f - 0.089f * index, 0.648f), LineScale, AnchorMiddleLeft, AlignLeft);

        internal TextMesh Fee(string label, string amount, string note)
        {
            Text(parts.PriceLabel, label, new Vector3(Centre, -0.205f, 0.6488f), PriceLabelScale, AnchorMiddleCenter, AlignCenter);
            var shown = Text(parts.Price, amount, new Vector3(Centre, -0.305f, 0.651f), PriceScale, AnchorMiddleCenter, AlignCenter);
            if (note != null) Text(parts.Label, note, new Vector3(Centre, -0.385f, 0.648f), SmallScale, AnchorMiddleCenter, AlignCenter);
            return shown;
        }

        internal BoardButton Button(string text, Vector3 position, Vector3 scale, Action clicked, string count = null)
        {
            var go = Object.Instantiate(parts.Accept, parts.PageRoot, false);
            go.transform.localPosition = position;
            go.transform.localScale = scale;
            var trigger = go.transform.Find("bg+trigger");
            var button = trigger.gameObject.AddComponent<BoardButton>();
            button.Clicked = clicked;
            var label = go.transform.Find("text");
            if (label) label.GetComponent<TextMesh>().text = text;
            var countText = go.transform.Find("text (mission count)");
            var countPlate = go.transform.Find("bg (mission count)");
            if (countText)
            {
                countText.gameObject.SetActive(count != null);
                if (count != null) countText.GetComponent<TextMesh>().text = count;
            }
            if (countPlate) countPlate.gameObject.SetActive(count != null);
            go.SetActive(true);
            return button;
        }

        internal BoardButton MainButton(string text, Action clicked, string count = null) => Button(text, ButtonSpot, Vector3.one, clicked, count);

        internal static void Relabel(BoardButton button, string text)
        {
            var label = button ? button.transform.parent.Find("text") : null;
            var mesh = label ? label.GetComponent<TextMesh>() : null;
            if (mesh) mesh.text = text;
        }

        internal MeshRenderer NameField(Action clicked)
        {
            var wrapper = new GameObject("shipwright name field") { layer = parts.PageRoot.gameObject.layer };
            wrapper.transform.SetParent(parts.PageRoot, false);
            wrapper.transform.localPosition = new Vector3(0f, 0.888f, 0.643f);
            wrapper.transform.localScale = new Vector3(0.8f, 0.62f, 1f);
            var plate = Object.Instantiate(parts.RowPlate, wrapper.transform, false);
            StripOutlines(plate);
            plate.transform.localPosition = Vector3.zero;
            plate.transform.localRotation = new Quaternion(-0.4999995f, -0.4999995f, -0.5000005f, 0.5000005f);
            plate.transform.localScale = new Vector3(0.3632541f, 0.6287296f, 0.2387897f);
            var button = plate.GetComponent<BoardButton>() ?? plate.AddComponent<BoardButton>();
            button.Clicked = clicked;
            button.KeepsTyping = true;
            var renderer = plate.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = parts.Medium;
            plate.SetActive(true);
            return renderer;
        }

        internal BoardButton Arrow(BoardRow source, Vector3 position, Action clicked, float size = 1f)
        {
            var wrapper = new GameObject("shipwright arrow") { layer = parts.PageRoot.gameObject.layer };
            wrapper.transform.SetParent(parts.PageRoot, false);
            wrapper.transform.localPosition = position;
            wrapper.transform.localScale = new Vector3(1.708292f, 2.592593f, 3.703676f) * size;
            var arrow = Object.Instantiate(source.Root, wrapper.transform, false);
            StripOutlines(arrow);
            arrow.transform.localPosition = new Vector3(0f, -0.0225f * arrow.transform.localScale.y, 0f);
            var trigger = arrow.transform.Find("bg+trigger");
            var button = trigger.GetComponent<BoardButton>() ?? trigger.gameObject.AddComponent<BoardButton>();
            button.Clicked = clicked;
            arrow.SetActive(true);
            return button;
        }

        internal static void StripOutlines(GameObject go)
        {
            foreach (var behaviour in go.GetComponentsInChildren<MonoBehaviour>(true))
                if (behaviour && behaviour.GetType().FullName == "cakeslice.Outline") Object.DestroyImmediate(behaviour);
        }

        internal void RouteMap(Port origin, Port destination)
        {
            if (!origin || !destination) return;
            bool unavailable = (!origin.oceanMapLocation && !origin.localMapLocation) || (!destination.oceanMapLocation && !destination.localMapLocation)
                || (origin.localMap != destination.localMap && (!origin.oceanMapLocation || !destination.oceanMapLocation));
            if (unavailable)
            {
                Vector3 globe = FloatingOriginManager.instance ? FloatingOriginManager.instance.GetGlobeCoords(destination.transform) : Vector3.zero;
                int lon = Mathf.RoundToInt(globe.x), lat = Mathf.RoundToInt(globe.z);
                if (parts.Coords)
                {
                    var coords = Object.Instantiate(parts.Coords, parts.PageRoot, false);
                    coords.GetComponent<TextMesh>().text = "(map unavailable)\n\napproximate location:\n" + lat + " " + (lat < 0 ? "S" : "N") + ", " + lon + " " + (lon < 0 ? "W" : "E");
                    coords.SetActive(true);
                }
                return;
            }
            bool ocean = origin.localMap != destination.localMap || origin.localMap == LocalMap.none || destination.localMap == LocalMap.none;
            Texture texture = ocean ? parts.OceanMap : origin.localMap == LocalMap.alankh ? parts.AlankhMap : origin.localMap == LocalMap.emerald ? parts.EmeraldMap
                : origin.localMap == LocalMap.medi ? parts.MediMap : origin.localMap == LocalMap.lagoon ? parts.LagoonMap : null;
            if (!texture) return;
            var map = MapCopy(texture);
            Transform from = ocean ? origin.oceanMapLocation : origin.localMapLocation;
            Transform to = ocean ? destination.oceanMapLocation : destination.localMapLocation;
            var line = map.GetComponentInChildren<LineRenderer>(true);
            if (line && from && to)
            {
                line.SetPosition(0, MapFit.Lifted(from.localPosition));
                line.SetPosition(1, MapFit.Lifted(to.localPosition));
            }
            var marker = map.transform.Find("Line destination");
            if (marker && to) marker.localPosition = MapFit.Lifted(to.localPosition);
            map.SetActive(true);
        }

        private GameObject MapCopy(Texture texture)
        {
            var map = Object.Instantiate(parts.Map, parts.PageRoot, false);
            var renderer = map.GetComponent<Renderer>();
            var material = new Material(renderer.sharedMaterial);
            materials.Add(material);
            renderer.sharedMaterial = material;
            material.SetTexture("_EmissionMap", texture);
            material.SetTexture("_MainTex", texture);
            return map;
        }

        internal Renderer Picture(Vector3 position, Vector3 scale)
        {
            var map = Object.Instantiate(parts.Map, parts.PageRoot, false);
            map.transform.localPosition = position;
            map.transform.localScale = scale;
            foreach (Transform child in map.transform) child.gameObject.SetActive(false);
            var collider = map.GetComponent<Collider>();
            if (collider) collider.enabled = false;
            map.SetActive(true);
            return map.GetComponent<Renderer>();
        }
    }

    internal static class TextFit
    {
        internal static float Width(TextMesh mesh, string text)
        {
            var font = mesh ? mesh.font : null;
            if (!font || string.IsNullOrEmpty(text)) return 0f;
            int size = mesh.fontSize > 0 ? mesh.fontSize : font.fontSize;
            font.RequestCharactersInTexture(text, size, mesh.fontStyle);
            float width = 0f;
            foreach (char c in text)
                if (font.GetCharacterInfo(c, out CharacterInfo info, size, mesh.fontStyle)) width += info.advance;
            return width * 0.1f * mesh.characterSize;
        }

        internal static Vector3 Corner(Transform t, Bounds b, int i) => t.localPosition + t.localRotation * Vector3.Scale(t.localScale,
            new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z));

        internal static float PlateWidth(Transform plate, MeshFilter filter, Transform text)
        {
            var mesh = filter ? filter.sharedMesh : null;
            if (!mesh) return 0f;
            Bounds b = mesh.bounds;
            Vector3 axis = text.localRotation * Vector3.right;
            float min = float.MaxValue, max = float.MinValue;
            for (int i = 0; i < 8; i++)
            {
                float along = Vector3.Dot(Corner(plate, b, i), axis);
                min = Math.Min(min, along);
                max = Math.Max(max, along);
            }
            return max - min;
        }

        internal static void Fit(BoardRow row, string text)
        {
            row.Text.text = text;
            row.Text.transform.localScale = row.TextScale;
            float allowed = PlateWidth(row.Plate.transform, row.Plate.GetComponent<MeshFilter>(), row.Text.transform) * 0.9f;
            float width = Width(row.Text, text) * Mathf.Abs(row.TextScale.x);
            if (allowed > 0f && width > allowed)
            {
                float k = allowed / width;
                row.Text.transform.localScale = new Vector3(row.TextScale.x * k, row.TextScale.y * k, row.TextScale.z);
            }
        }
    }

    internal abstract class QuietButton : GoPointerButton
    {
        public override void Start()
        {
            base.Start();
            UpdateColor();
        }
    }

    internal sealed class BoardButton : QuietButton
    {
        internal Action Clicked;
        internal bool KeepsTyping;

        public override void OnActivate()
        {
            if (!KeepsTyping) NameEditor.Commit();
            if (Clicked == null) return;
            try { Clicked(); }
            catch (Exception e) { Log.Error("Board button failed: " + e); }
        }

        public override void OnActivateHit(RaycastHit hit)
        {
            Physics.SyncTransforms();
            if (!Physics.Raycast(hit.point + hit.normal * 0.1f, -hit.normal, out var now, 0.2f, 1 << gameObject.layer)) return;
            var under = now.collider.GetComponent<BoardButton>();
            if (under) under.Look(null);
        }
    }

    internal sealed class BoardRow
    {
        internal GameObject Root;
        internal BoardButton Button;
        internal MeshRenderer Plate;
        internal TextMesh Text;
        internal Vector3 TextScale;
    }

    internal sealed class BoardParts
    {
        internal GameObject Root;
        internal Transform List, Details, PageRoot;
        internal readonly BoardRow[] Rows = new BoardRow[6];
        internal const float RowStep = 0.0483f;
        internal const int PagedRows = 5;
        internal BoardRow OrderTab, ShipsTab, Back, Next, Previous;
        internal TextMesh PageCount;
        internal GameObject Title, Label, Value, PriceLabel, Price, Note, Coords, Accept, Map, RowPlate;
        internal Material Lit, Medium, Dark;
        internal Texture OceanMap, AlankhMap, EmeraldMap, MediMap, LagoonMap;

        internal static readonly string[] Copied = { "mission_list_UI_bg", "current mission buttons", "mission_details_UI_bg" };

        internal static readonly string[] ListParts =
            { "mission button", "mission button (1)", "mission button (2)", "mission button (3)", "mission button (4)", "page buttons" };
        internal static readonly string[] PageParts =
        {
            "mission button (back)", "mission button (next", "mission button (previous", "text (page count)",
            "mission button (world", "mission button (local)",
        };

        internal bool Alive => Root;

        internal static Transform Part(Transform root, string path)
        {
            if (!root) return null;
            var found = root.Find(path);
            if (found) return found;
            string name = path.Substring(path.LastIndexOf('/') + 1);
            return root.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t != root && (t.name == path || t.name == name));
        }

        internal static BoardParts Build()
        {
            var list = MissionListUI.instance;
            var details = MissionDetailsUI.instance;
            if (!list || !details) { Log.Error("Board: the vanilla mission board was not found."); return null; }
            Transform vanilla = list.transform;
            var parts = new BoardParts();
            try
            {
                parts.ReadVanilla(vanilla, details);
                parts.Copy(vanilla, GameAccess.MissionBoardAnchor(list) ?? vanilla.parent);
                parts.Wire();
                return parts;
            }
            catch (Exception e)
            {
                Log.Error("Board: building it failed: " + e);
                if (parts.Root) Object.Destroy(parts.Root);
                return null;
            }
        }

        private void ReadVanilla(Transform vanilla, MissionDetailsUI details)
        {
            var worldTab = Part(Part(vanilla, "current mission buttons/page buttons/mission button (world"), "bg+trigger");
            var tab = worldTab ? worldTab.GetComponent<GPButtonMissionListWorld>() : null;
            Lit = tab ? tab.activeMat : null;
            Dark = tab ? tab.inactiveMat : null;
            var count = Part(Part(Part(vanilla, "mission_details_UI_bg/details UI"), "accept/cancel button"), "bg (mission count)");
            Medium = count ? count.GetComponent<Renderer>().sharedMaterial : null;
            foreach (var material in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (!material) continue;
                if (!Lit && material.name == "notification_UI_Lit") Lit = material;
                else if (!Medium && material.name == "notification_UI_Lit Medium") Medium = material;
                else if (!Dark && material.name == "notification_UI_Lit Dark") Dark = material;
            }
            OceanMap = GameAccess.Get<Texture>(details, "oceanMap");
            AlankhMap = GameAccess.Get<Texture>(details, "alankhMap");
            EmeraldMap = GameAccess.Get<Texture>(details, "emeraldMap");
            MediMap = GameAccess.Get<Texture>(details, "mediMap");
            LagoonMap = GameAccess.Get<Texture>(details, "lagoonMap");
        }

        private void Copy(Transform vanilla, Transform anchor)
        {
            Root = new GameObject("Shipwright board") { layer = vanilla.gameObject.layer };
            Root.SetActive(false);
            Root.transform.SetParent(anchor, false);
            Root.transform.localPosition = Vector3.zero;
            Root.transform.localRotation = Quaternion.identity;
            Root.transform.localScale = Vector3.one;
            foreach (string name in Copied)
            {
                var source = Part(vanilla, name);
                if (!source) throw new InvalidOperationException("mission UI/" + name + " is missing");
                var copy = Object.Instantiate(source.gameObject, Root.transform, false);
                copy.name = name;
                copy.SetActive(true);
            }
            foreach (var behaviour in Root.GetComponentsInChildren<MonoBehaviour>(true))
                if (behaviour && (behaviour is GoPointerButton || behaviour.GetType().FullName == "cakeslice.Outline"))
                    Object.DestroyImmediate(behaviour);
            RestoreList(Part(Root.transform, "current mission buttons"));
        }

        private static void RestoreList(Transform list)
        {
            var pages = Part(list, "page buttons");
            if (!pages) throw new InvalidOperationException("a mission board button is missing");
            foreach (string name in PageParts)
            {
                var part = Part(list, name);
                if (!part || part.parent == pages) continue;
                Log.Info("Board: the mission board's \"" + name + "\" was moved by another mod; the copy puts it back.");
                part.SetParent(pages, true);
            }
            DropAdded(list, ListParts);
            DropAdded(pages, PageParts);
        }

        private static void DropAdded(Transform parent, string[] vanilla)
        {
            foreach (var child in parent.Cast<Transform>().Where(c => !vanilla.Contains(c.name)).ToList())
            {
                Log.Info("Board: \"" + child.name + "\", added to the mission board by another mod, is left out of the copy.");
                Object.DestroyImmediate(child.gameObject);
            }
        }

        private void Wire()
        {
            List = Part(Root.transform, "current mission buttons");
            var fifth = Part(List, "mission button (4)");
            if (!fifth) throw new InvalidOperationException("a mission board button is missing");
            var sixth = Object.Instantiate(fifth.gameObject, List, false);
            sixth.name = "mission button (5)";
            sixth.transform.localPosition = fifth.localPosition - new Vector3(0f, RowStep, 0f);
            for (int i = 0; i < Rows.Length; i++)
                Rows[i] = Row(Part(List, i == 0 ? "mission button" : "mission button (" + i + ")"));
            Transform pages = Part(List, "page buttons");
            OrderTab = Row(Part(pages, "mission button (local)"));
            ShipsTab = Row(Part(pages, "mission button (world"));
            Back = Row(Part(pages, "mission button (back)"));
            Next = Row(Part(pages, "mission button (next"));
            Previous = Row(Part(pages, "mission button (previous"));
            PageCount = Part(pages, "text (page count)").GetComponent<TextMesh>();
            RowPlate = Rows[0].Plate.gameObject;
            foreach (var shown in new[] { List.gameObject, pages.gameObject, ShipsTab.Root, Back.Root })
                shown.SetActive(true);

            Details = Part(Root.transform, "mission_details_UI_bg/details UI");
            Details.gameObject.SetActive(true);
            foreach (Transform child in Details)
            {
                var text = child.GetComponent<TextMesh>();
                switch (child.name)
                {
                    case "text name": Title = child.gameObject; break;
                    case "text (destination)": Value = child.gameObject; break;
                    case "text (total gold)": Price = child.gameObject; break;
                    case "text (distance)": Note = child.gameObject; break;
                    case "text (coords)": Coords = child.gameObject; break;
                    case "accept/cancel button": Accept = child.gameObject; break;
                    case "map": Map = child.gameObject; break;
                    case "static text":
                        if (text && text.text == "Origin port:") Label = child.gameObject;
                        else if (text && text.text == "Reward:") PriceLabel = child.gameObject;
                        break;
                }
                child.gameObject.SetActive(false);
            }
            if (!Title || !Label || !Value || !PriceLabel || !Price || !Note || !Accept || !Map)
                throw new InvalidOperationException("details UI has changed");
            PageRoot = new GameObject("Shipwright page") { layer = Details.gameObject.layer }.transform;
            PageRoot.SetParent(Details, false);
        }

        private static BoardRow Row(Transform root)
        {
            if (!root) throw new InvalidOperationException("a mission board button is missing");
            var trigger = root.Find("bg+trigger");
            var text = root.Find("text");
            var row = new BoardRow
            {
                Root = root.gameObject,
                Button = trigger.gameObject.AddComponent<BoardButton>(),
                Plate = trigger.GetComponent<MeshRenderer>(),
                Text = text ? text.GetComponent<TextMesh>() : null,
            };
            if (row.Text) row.TextScale = row.Text.transform.localScale;
            return row;
        }
    }

    internal static class NameEditor
    {
        internal static bool Typing { get; private set; }
        private static int escFrame = -1;
        private static string buffer = "";
        private static Action<string> save;
        private static Action redraw;
        private static float blinkTime;
        private static bool caretDrawn;

        internal static bool BlocksKeys => Typing && Board.IsOpen || escFrame == Time.frameCount;

        internal static void Begin(string typed, Action<string> onSave, Action onRedraw)
        {
            Commit();
            buffer = ShipNames.Clean(typed);
            save = onSave;
            redraw = onRedraw;
            Typing = true;
            blinkTime = Time.unscaledTime;
            caretDrawn = true;
            redraw?.Invoke();
        }

        private static bool Caret => (int)((Time.unscaledTime - blinkTime) * 2f) % 2 == 0;

        internal static string Shown => buffer + (Caret ? "_" : " ");

        internal static void Commit()
        {
            if (!Typing) return;
            Typing = false;
            var onSave = save;
            var onRedraw = redraw;
            save = null;
            redraw = null;
            try { onSave?.Invoke(ShipNames.Clean(buffer)); }
            catch (Exception e) { Log.Error("Saving the name failed: " + e); }
            onRedraw?.Invoke();
        }

        internal static void Cancel()
        {
            if (!Typing) return;
            Typing = false;
            var onRedraw = redraw;
            save = null;
            redraw = null;
            onRedraw?.Invoke();
        }

        internal static void Update()
        {
            if (!Typing) return;
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                escFrame = Time.frameCount;
                Cancel();
                return;
            }
            string typed = Input.inputString;
            if (!string.IsNullOrEmpty(typed))
            {
                foreach (char c in typed)
                {
                    if (c == '\b') { if (buffer.Length > 0) buffer = buffer.Substring(0, buffer.Length - 1); }
                    else if (c == '\n' || c == '\r') { Commit(); return; }
                    else if (ShipNames.Allowed(c) && buffer.Length < ShipNames.MaxLength) buffer += c;
                }
                blinkTime = Time.unscaledTime;
            }
            else if (Caret == caretDrawn) return;
            caretDrawn = Caret;
            redraw?.Invoke();
        }
    }

    [HarmonyPatch(typeof(GameInput), nameof(GameInput.GetKey))]
    internal static class TypingGetKeyPatch
    {
        private static bool Prefix(ref bool __result) { if (!NameEditor.BlocksKeys) return true; __result = false; return false; }
    }

    [HarmonyPatch(typeof(GameInput), nameof(GameInput.GetKeyDown))]
    internal static class TypingGetKeyDownPatch
    {
        private static bool Prefix(ref bool __result) { if (!NameEditor.BlocksKeys) return true; __result = false; return false; }
    }

    [HarmonyPatch(typeof(GameInput), nameof(GameInput.GetKeyUp))]
    internal static class TypingGetKeyUpPatch
    {
        private static bool Prefix(ref bool __result) { if (!NameEditor.BlocksKeys) return true; __result = false; return false; }
    }

    [HarmonyPatch(typeof(GameInput), nameof(GameInput.GetScrollAxis))]
    internal static class TypingScrollPatch
    {
        private static bool Prefix(ref float __result) { if (!NameEditor.BlocksKeys) return true; __result = 0f; return false; }
    }

    [HarmonyPatch(typeof(InventoryHotkeys), "Update")]
    internal static class TypingHotkeysPatch
    {
        private static bool Prefix() => !NameEditor.BlocksKeys;
    }

    [HarmonyPatch(typeof(StartMenu), "LateUpdate")]
    internal static class TypingPauseMenuPatch
    {
        private static bool Prefix() => !NameEditor.BlocksKeys;
    }
}

namespace ShipwrightAndTransport.Compat
{

    internal static class Mods
    {
        internal const string OldChronianGuid = "com.Aquilartz.OldChronian";
        internal const string EconomyOverhaulGuid = "DogEggz.EconomyOverhaul";
        internal const string DinghiesGuid = "pr0skynesis.dinghies";
        internal const string SwappableStaysailGuid = "DogEggz";

        internal static bool Installed(string guid) => Chainloader.PluginInfos.ContainsKey(guid);
        internal static bool OldChronian => Installed(OldChronianGuid);

        private static readonly Dictionary<string, Type> types = new Dictionary<string, Type>();
        private static Dictionary<string, Assembly> assemblies;
        private static Dictionary<string, Type> allTypes;
        private static int loads, loadsSeen = -1;

        static Mods()
        {
            AppDomain.CurrentDomain.AssemblyLoad += (sender, e) =>
            {
                try { if (MayHoldModTypes(e.LoadedAssembly.IsDynamic, e.LoadedAssembly.GetName().Name)) System.Threading.Interlocked.Increment(ref loads); }
                catch (Exception) { System.Threading.Interlocked.Increment(ref loads); }
            };
        }

        internal static bool MayHoldModTypes(bool dynamic, string name) => !dynamic && (name == null || !name.StartsWith("DMDASM.", StringComparison.Ordinal));

        internal static Type TypeNamed(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            bool cached = types.TryGetValue(fullName, out var known);
            if (cached && known != null) return known;
            int count = System.Threading.Volatile.Read(ref loads);
            if (cached && count == loadsSeen) return null;
            if (count != loadsSeen)
            {
                loadsSeen = count;
                allTypes = null;
                assemblies = new Dictionary<string, Assembly>();
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string name = assembly.GetName().Name;
                    if (!assemblies.ContainsKey(name)) assemblies[name] = assembly;
                }
            }
            Type found = null;
            int dot = fullName.IndexOf('.');
            if (dot > 0 && assemblies.TryGetValue(fullName.Substring(0, dot), out var own))
            {
                try { found = own.GetType(fullName, false); }
                catch (Exception) { found = null; }
            }
            if (found == null)
            {
                if (allTypes == null)
                {
                    allTypes = new Dictionary<string, Type>();
                    foreach (var type in AccessTools.AllTypes())
                        if (type != null && type.FullName != null && !allTypes.ContainsKey(type.FullName)) allTypes[type.FullName] = type;
                }
                allTypes.TryGetValue(fullName, out found);
            }
            types[fullName] = found;
            return found;
        }

        internal static Func<int, bool> StaticBool(string typeName, string methodName)
        {
            var type = TypeNamed(typeName);
            var method = type != null ? AccessTools.Method(type, methodName, new[] { typeof(int) }) : null;
            if (method == null || !method.IsStatic || method.ReturnType != typeof(bool)) return null;
            return (Func<int, bool>)Delegate.CreateDelegate(typeof(Func<int, bool>), method);
        }

        internal static T Static<T>(Type type, string methodName, params Type[] parameters) where T : Delegate
        {
            var method = type != null ? AccessTools.Method(type, methodName, parameters) : null;
            if (method == null || !method.IsStatic || method.ReturnType != typeof(T).GetMethod("Invoke").ReturnType) return null;
            return Delegate.CreateDelegate(typeof(T), method, false) as T;
        }

        internal static void ApplyLatePatches(Harmony harmony)
        {
            EconomyOverhaul.PatchOwnShips(harmony);
            VirtualCrew.Apply(harmony);
#if SAILING
            VirtualCrew.KeepOffShipsInService(harmony);
#endif
            Sailing.SailingPatches.HoldCustomIslandUnload(harmony);
            Sailing.CompatibilityGate.Settle();
        }
    }

    internal static class EconomyOverhaul
    {
        private static bool resolved, failed;
        private static Func<int, bool> isRented, isPledged, isFinanced;
        private static Func<int, object> seized;
        private static Action<PurchasableBoat> showSale;
        private static Func<int, int, string> fleetRefusal;
        private static Func<GameObject, string> fleetRig;
        private static Func<int, int, string, string, int> fleetAdd;
        private static Func<GameObject, string> fleetSailRefusal;
        private static Func<int, int, string, string, int, int> fleetAddKept;
        private static Func<int, int> fleetKept, fleetMoving;
        private static Func<int, float> feeFactor;
        private static Func<int[]> wharfHouses;
        private static Func<int, int> wharfPort;
        private static Func<int, GameObject> wharfDocuments;

        private static bool WharvesKnown => wharfHouses != null && wharfPort != null && wharfDocuments != null;
        internal static int[] WharfHouses()
        {
            Resolve();
            if (!WharvesKnown) return null;
            try { return wharfHouses(); } catch (Exception e) { Failed(e); return null; }
        }
        internal static int WharfPort(int house)
        {
            Resolve();
            if (!WharvesKnown) return -1;
            try { return wharfPort(house); } catch (Exception e) { Failed(e); return -1; }
        }
        internal static GameObject WharfDocuments(int house)
        {
            Resolve();
            if (!WharvesKnown) return null;
            try { return wharfDocuments(house); } catch (Exception e) { Failed(e); return null; }
        }

        internal static bool IsRented(int saveIndex) { Resolve(); return Ask(isRented, saveIndex); }
        internal static bool IsPledged(int saveIndex) { Resolve(); return Ask(isPledged, saveIndex); }
        internal static bool IsFinanced(int itemId) { Resolve(); return Ask(isFinanced, itemId); }

        internal static bool FleetKnown { get { Resolve(); return FleetKnownResolved; } }
        internal static string FleetRefusal(int region, int hull) { Resolve(); return fleetRefusal == null ? "Not available" : Ask(() => fleetRefusal(region, hull), "Not available"); }
        internal static string FleetRig(GameObject boat) { Resolve(); return fleetRig == null ? null : Ask(() => fleetRig(boat), null); }
        internal static int FleetAdd(int region, int hull, string name, string rig) { Resolve(); return fleetAdd == null ? -1 : Ask(() => fleetAdd(region, hull, name, rig), -1); }
        internal static string FleetSailRefusal(GameObject boat) { Resolve(); return fleetSailRefusal == null ? null : Ask(() => fleetSailRefusal(boat), null); }
        internal static bool KeptKnown { get { Resolve(); return FleetKnownResolved && fleetAddKept != null && fleetKept != null; } }
        internal static int FleetAddKept(int region, int hull, string name, string rig, int saveIndex) { Resolve(); return fleetAddKept == null ? -1 : Ask(() => fleetAddKept(region, hull, name, rig, saveIndex), -1); }
        internal static int FleetKept(int saveIndex) { Resolve(); return fleetKept == null ? 0 : Ask(() => fleetKept(saveIndex), -1); }
        internal static bool MovingKnown { get { Resolve(); return fleetMoving != null; } }
        internal static int FleetMoving(int saveIndex) { Resolve(); return fleetMoving == null ? 0 : Ask(() => fleetMoving(saveIndex), -1); }
        internal static float FeeFactor(int region) { Resolve(); return feeFactor == null ? 1f : Ask(() => feeFactor(region), 1f); }

        private static void Resolve()
        {
            if (resolved) return;
            resolved = true;
            if (!Mods.Installed(Mods.EconomyOverhaulGuid)) return;
            isRented = Mods.StaticBool("EconomyOverhaul.Rentals", "IsIndex");
            isPledged = Mods.StaticBool("EconomyOverhaul.Bottomry", "Pledged");
            isFinanced = Mods.StaticBool("EconomyOverhaul.Loans", "Financed");
            seized = SeizedQuery(Mods.TypeNamed("EconomyOverhaul.Bottomry"));
            showSale = ShowSaleAction(Mods.TypeNamed("EconomyOverhaul.Pledges"));
            var fleet = Mods.TypeNamed("EconomyOverhaul.OfficeFleetApi");
            fleetRefusal = Mods.Static<Func<int, int, string>>(fleet, "Refusal", typeof(int), typeof(int));
            fleetRig = Mods.Static<Func<GameObject, string>>(fleet, "RigOf", typeof(GameObject));
            fleetAdd = Mods.Static<Func<int, int, string, string, int>>(fleet, "Add", typeof(int), typeof(int), typeof(string), typeof(string));
            fleetSailRefusal = Mods.Static<Func<GameObject, string>>(fleet, "SailRefusal", typeof(GameObject));
            fleetAddKept = Mods.Static<Func<int, int, string, string, int, int>>(fleet, "AddKept", typeof(int), typeof(int), typeof(string), typeof(string), typeof(int));
            fleetKept = Mods.Static<Func<int, int>>(fleet, "Kept", typeof(int));
            fleetMoving = Mods.Static<Func<int, int>>(fleet, "Moving", typeof(int));
            feeFactor = Mods.Static<Func<int, float>>(fleet, "FeeFactor", typeof(int));
            var wharf = Mods.TypeNamed("EconomyOverhaul.OfficeWharfApi");
            wharfHouses = Mods.Static<Func<int[]>>(wharf, "Standing");
            wharfPort = Mods.Static<Func<int, int>>(wharf, "Port", typeof(int));
            wharfDocuments = Mods.Static<Func<int, GameObject>>(wharf, "Documents", typeof(int));
            Log.Info("EconomyOverhaul found. Rented ships: " + (isRented != null ? "recognised" : "NOT recognised, so they count as owned") +
                ". Bottomry pledges: " + (isPledged != null ? "recognised" : "NOT recognised") +
                ". Seized ships: " + (seized != null && showSale != null ? "recognised" : "NOT recognised, so a copy it seized is yours again after a load") +
                ". Financed cargo: " + (isFinanced != null ? "recognised" : "NOT recognised, so a sale can't refuse it and its loan stays open") +
                ". Trade fleet: " + (FleetKnownResolved ? "recognised" : "NOT recognised, so no Add to trade fleet button") +
                ". Originals in the fleet: " + (FleetKnownResolved && fleetAddKept != null && fleetKept != null ? "recognised" : "NOT recognised, so only copies join") +
                ". Traders moving to a stored ship: " + (fleetMoving != null ? "recognised" : "NOT recognised, so none is held for them") +
                ". The Dockmaster's cheaper fees: " + (feeFactor != null ? "recognised" : "NOT recognised, so every fee is whole") +
                ". Office wharves: " + (WharvesKnown ? "recognised" : "NOT recognised (an EconomyOverhaul from before its wharves), so none is served") + ".");
        }

        private static bool FleetKnownResolved => fleetRefusal != null && fleetRig != null && fleetAdd != null;

        internal static Func<int, object> SeizedQuery(Type bottomry)
        {
            var method = bottomry != null ? AccessTools.Method(bottomry, "Seized", new[] { typeof(int) }) : null;
            if (method == null || !method.IsStatic || method.ReturnType == typeof(void) || method.ReturnType.IsValueType) return null;
            return index => method.Invoke(null, new object[] { index });
        }

        internal static Action<PurchasableBoat> ShowSaleAction(Type pledges)
        {
            var method = pledges != null ? AccessTools.Method(pledges, "ShowSale", new[] { typeof(PurchasableBoat) }) : null;
            if (method == null || !method.IsStatic || method.ReturnType != typeof(void)) return null;
            return boat => method.Invoke(null, new object[] { boat });
        }

        internal static bool HandBackIfSeized(PurchasableBoat boat)
        {
            Resolve();
            var saveable = boat ? boat.GetComponent<SaveableObject>() : null;
            if (seized == null || !saveable || !saveable.extraSetting) return false;
            try
            {
                if (seized(saveable.sceneIndex) == null) return false;
                saveable.extraSetting = false;
                if (GameState.lastOwnedBoat == boat.transform) GameState.lastOwnedBoat = null;
                showSale?.Invoke(boat);
                Log.Info(Ships.NameOf(saveable.sceneIndex) + " was seized by EconomyOverhaul's bottomry: after the load it is not yours (handed back as EconomyOverhaul hands back its seized ships).");
                return true;
            }
            catch (Exception e)
            {
                Log.Warn("Handing a seized copy back to EconomyOverhaul's lender failed: " + (e is TargetInvocationException t && t.InnerException != null ? t.InnerException.Message : e.Message));
                return false;
            }
        }

        private static bool Ask(Func<int, bool> query, int id)
        {
            if (query == null) return false;
            try { return query(id); }
            catch (Exception e) { Failed(e); return false; }
        }

        private static T Ask<T>(Func<T> call, T fallback)
        {
            try { return call(); }
            catch (Exception e) { Failed(e); return fallback; }
        }

        private static void Failed(Exception e)
        {
            if (failed) return;
            failed = true;
            Log.Warn("Asking EconomyOverhaul failed: " + e.Message);
        }

        internal static void PatchOwnShips(Harmony harmony)
        {
            if (!Mods.Installed(Mods.EconomyOverhaulGuid)) return;
            var type = Mods.TypeNamed("EconomyOverhaul.Pledges");
            var method = type != null ? AccessTools.Method(type, "OwnShips", Type.EmptyTypes) : null;
            if (method == null || method.ReturnType != typeof(IEnumerable<PurchasableBoat>))
            {
                Log.Warn("EconomyOverhaul's Pledges.OwnShips was not found; its forced moves may pick a stored ship.");
                return;
            }
            try { harmony.Patch(method, postfix: new HarmonyMethod(typeof(EconomyOverhaul), nameof(OwnShipsPostfix))); }
            catch (Exception e) { Log.Warn("Patching EconomyOverhaul's Pledges.OwnShips failed: " + e.Message); }
        }

        private static void OwnShipsPostfix(ref IEnumerable<PurchasableBoat> __result)
        {
            if (__result != null) __result = __result.Where(b => b && !Storage.IsAway(b.transform)).ToList();
        }
    }

    internal static class SwappableStaysail
    {
        private static bool resolved;
        private static Func<bool> active;

        internal static bool SailMakerOn
        {
            get
            {
                if (!resolved)
                {
                    resolved = true;
                    var type = Mods.TypeNamed("SwappableStaysail.SailmakerSession");
                    var getter = type != null ? AccessTools.PropertyGetter(type, "Active") : null;
                    if (getter != null && getter.IsStatic && getter.ReturnType == typeof(bool))
                        active = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter);
                    if (Mods.Installed(Mods.SwappableStaysailGuid))
                        Log.Info("Swappable Staysail found. Its Sail Maker mode: " + (active != null ? "recognised" : "NOT recognised, so Store ship shows in it too") + ".");
                }
                try { return active != null && active(); }
                catch { return false; }
            }
        }
    }

    internal static class Dinghies
    {
        private static bool resolved;
        private static FieldInfo list, boat;

        internal static bool Stowed(PurchasableBoat ship)
        {
            if (!resolved)
            {
                resolved = true;
                if (Mods.Installed(Mods.DinghiesGuid))
                {
                    var type = Mods.TypeNamed("DinghiesScripts.Davits");
                    list = type != null ? AccessTools.Field(type, "list") : null;
                    boat = type != null ? AccessTools.Field(type, "boat") : null;
                    Log.Info("Dinghies found. Cutters stowed on davits: " + (list != null && boat != null ? "recognised" : "NOT recognised, so a ship is stored with its cutter still on them") + ".");
                }
            }
            if (list == null || boat == null || !ship) return false;
            try
            {
                if (!(list.GetValue(null) is IList davits)) return false;
                foreach (var item in davits)
                {
                    var davit = item as Component;
                    var stowed = davit ? boat.GetValue(davit) as GameObject : null;
                    if (!stowed) continue;
                    if (davit.transform.IsChildOf(ship.transform) || stowed.transform.IsChildOf(ship.transform) || ship.transform.IsChildOf(stowed.transform)) return true;
                }
            }
            catch (Exception e) { Log.Warn("Reading Dinghies' davits failed: " + e.Message); }
            return false;
        }
    }
}

#if !SAILING

namespace ShipwrightAndTransport.Sailing
{
    internal static class Voyages
    {
        internal const string Off = "Sailing transport is off.";

        internal static void Init(ConfigFile config, Harmony harmony) { }
        internal static void Update() { }
        internal static void FixedUpdate() { }
        internal static void CaptureForSave() { }
        internal static void Reset() { }
        internal static void AfterLoad() { }
        internal static Voyage Of(int saveIndex) => null;
        internal static string WhyCarried(StoredShip stored) => Off;
        internal static string WhyNoServiceBerth(string from) => null;
        internal static string BerthRefusal(StoredShip stored, ShipyardInfo info) => null;
        internal static string ReleaseRefusal(ShipyardInfo info) => null;

        internal static VoyageJob PlanJob(StoredShip stored, Transport.Quote quote, Shipyard yard, out string why)
        {
            why = Off;
            return null;
        }

        internal static IEnumerator Board(TransportRecord record, StoredShip stored, Shipyard yard) { yield break; }
    }

    internal sealed class Voyage
    {
        internal VoyageJob Job;
    }

    internal sealed class VoyageJob
    {
        internal double done, clockHour, speed, length;
        internal SailingJob ToRecord() => null;
    }

    internal static class TurnCircle
    {
        internal static List<TurnCircleRecord> Capture() => State.Save.turnCircles ?? new List<TurnCircleRecord>();
        internal static void Restore(IEnumerable<TurnCircleRecord> records) { }
        internal static void Reset() { }
    }

    internal static class SailingPatches
    {
        internal static void HoldCustomIslandUnload(Harmony harmony) { }
    }

    internal static class CompatibilityGate
    {
        internal static void Settle() { }
    }
}
#endif
