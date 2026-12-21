using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ShipwrightAndTransport
{

    internal static class Storage
    {
        internal static StoredShip RecordOf(int index) => State.Save.stored.Find(s => s.saveIndex == index);

        internal static bool IsAway(int index)
        {
            var transport = Transport.RecordOf(index);
            return RecordOf(index) != null || transport != null && transport.mode == 1;
        }

        internal static bool IsAway(Transform boatRoot)
        {
            var saveable = boatRoot ? boatRoot.GetComponent<SaveableObject>() : null;
            return saveable && IsAway(saveable.sceneIndex);
        }

        internal static float FeeFactor(int region) => region < 0 ? 1f : Mathf.Clamp01(Compat.EconomyOverhaul.FeeFactor(region));

        internal static float FeeFactor(ShipyardInfo info) => FeeFactor(FleetRegion(info));

        internal static int DailyFee(StoredShip record, int currency)
        {
            var info = Shipyards.ByName(record.shipyard);
            return Fees.FreeStorage(info) ? 0 : Fees.Coins(Fees.StorageUnits(record.feeUnits, record.cargoUnits), Money.Rate(currency) * FeeFactor(info));
        }

        internal static int CargoValue(int index)
        {
            long sum = 0;
            foreach (var prefab in Aboard(index))
            {
                var item = prefab.GetComponent<ShipItem>();
                if (item && item.value > 0) sum += item.value;
            }
            return (int)Math.Min(int.MaxValue, sum);
        }

        internal static int Days(StoredShip record) => Fees.StorageDays(GameClock.Day, record.dayStored);

        internal static int FeeDue(StoredShip record, int currency) => Held(record) ? 0 : Fees.StorageDue(Days(record), DailyFee(record, currency));

        internal const float BaghlahHull = 27.8f;
        internal static float LengthOf(PurchasableBoat boat, int hull)
        {
            if (hull == 30) return BaghlahHull;
            var capsule = boat ? boat.GetComponent<CapsuleCollider>() : null;
            if (!capsule) return 10f;
            Vector3 scale = boat.transform.localScale;
            float axis = capsule.direction == 0 ? scale.x : capsule.direction == 1 ? scale.y : scale.z;
            return capsule.height * Mathf.Abs(axis);
        }

        internal static string RefusalToStore(PurchasableBoat boat) => RefusalToStore(boat, false);

        internal static string RefusalToStore(PurchasableBoat boat, bool tow)
        {
            int index = Ships.IndexOf(boat);
            if (!tow && Transport.RecordOf(index) != null) return Tow.Booked;
            var items = boat.GetComponent<BoatLocalItems>();
            int filled = FilledCrates(index, tow ? items : null).Count;
            if (filled > 0) return FilledCratesText(filled);
            if (GameState.loadingBoatLocalItems || (!tow && !packedInMenu.Contains(index) && GameAccess.CacheHoldsItems(items))) return CargoLoading;
            if (index == 212) return "This boat stays with\nthe Leopard.";
            string held = PledgedOrAttached(boat, index);
            if (held != null) return held;
            if (Parking.FreeSlot(State.Save.stored) < 0) return FieldFull;
            return null;
        }

        internal static string PledgedOrAttached(PurchasableBoat boat, int index) =>
            Compat.EconomyOverhaul.IsPledged(index) ? "Repay the loan first." : AttachedBoat(boat);

        internal const string CargoLoading = "Cargo is still loading.";

        private static readonly HashSet<int> packedInMenu = new HashSet<int>();

        internal static bool Storing { get; private set; }

        internal static string FilledCratesText(int count) =>
            count == 1 ? "Take the items out of\nthe crate first." : "Take the items out of\nthe " + count + " crates first.";

        internal static HashSet<int> FilledCrates(int index, BoatLocalItems cache)
        {
            var hers = new HashSet<int>();
            var items = new List<CrateRule.Item>();
            if (index <= 0) return new HashSet<int>();
            var prefabs = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentPrefabs() : null;
            if (prefabs != null)
                foreach (var prefab in prefabs)
                {
                    if (!prefab) continue;
                    items.Add(new CrateRule.Item(prefab.instanceId, prefab.GetParentObject(), prefab.currentCrateId));
                    if (prefab.GetParentObject() == index) hers.Add(prefab.instanceId);
                }
            var cached = cache ? cache.GetCachedItems() : null;
            if (cached != null)
                foreach (var data in cached)
                    if (data != null) { items.Add(new CrateRule.Item(data.instanceId, index, data.crateId)); hers.Add(data.instanceId); }
            return CrateRule.FilledCrates(hers, items);
        }

        internal static IEnumerator LogCratesAfterLoad()
        {
            yield return new WaitForSecondsRealtime(3f);
            foreach (var ship in Ships.Owned())
                if (ship.Boat) LogCrates("after load", ship.Index, ship.Boat.GetComponent<BoatLocalItems>());
        }

        internal static void LogCrates(string when, int index, BoatLocalItems cache)
        {
            if (!Log.Verbose || index <= 0) return;
            var crates = FilledCrates(index, cache);
            var found = new List<string>();
            var prefabs = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentPrefabs() : null;
            if (prefabs != null)
                foreach (var prefab in prefabs)
                    if (prefab && CrateRule.InCrate(new CrateRule.Item(prefab.instanceId, 0, prefab.currentCrateId), crates))
                        found.Add(prefab.name + " in " + prefab.currentCrateId);
            var cached = cache ? cache.GetCachedItems() : null;
            if (cached != null)
                foreach (var data in cached)
                    if (data != null && CrateRule.InCrate(new CrateRule.Item(data.instanceId, 0, data.crateId), crates))
                        found.Add("packed " + data.instanceId + " in " + data.crateId);
            Log.Debug("Crate check (" + when + ", " + Ships.NameOf(index) + "): " + found.Count + " item(s) in " + crates.Count + " crate(s)" +
                (found.Count > 0 ? ": " + string.Join(", ", found.ToArray()) : "") + ".");
        }

        internal static int CargoAboard(int index, BoatLocalItems items) => (int)Math.Min(int.MaxValue, (long)CargoValue(index) + CachedCargoValue(items));

        internal static int CachedCargoValue(BoatLocalItems items)
        {
            var cached = items ? items.GetCachedItems() : null;
            if (cached == null) return 0;
            long sum = 0;
            foreach (var data in cached)
            {
                var prefab = data != null ? PrefabOf(data.prefabIndex) : null;
                var item = prefab ? prefab.GetComponent<ShipItem>() : null;
                if (!item) continue;
                int value = PackedValue(item, data.itemAmount);
                var crate = item as ShipItemCrate;
                var contained = crate ? GameAccess.Get<GameObject>(crate, "containedPrefab") : null;
                var goods = contained ? contained.GetComponent<ShipItem>() : null;
                if (goods) value = Fees.Round((float)goods.value * (crate.smokedFood ? 1.2f : 1f) * crate.amount) + 20;
                if (PlateData.StyleOfPrefab(data.prefabIndex) != null) value = PlateScaling.Value(value, Plates.RecordOf(data.instanceId));
                if (value > 0) sum += value;
            }
            return (int)Math.Min(int.MaxValue, sum);
        }

        internal static int PackedValue(ShipItem prefab, float amount)
        {
            if (prefab is ShipItemSalt) return Fees.Round(amount * 10f) + 5;
            if (prefab is ShipItemScroll && prefab.value == 0) return amount > 2f ? 120 : 30;
            return prefab.value;
        }

        internal static GameObject PrefabOf(int prefabIndex)
        {
            var directory = PrefabsDirectory.instance ? PrefabsDirectory.instance.directory : null;
            return directory != null && prefabIndex >= 0 && prefabIndex < directory.Length ? directory[prefabIndex] : null;
        }

        internal static string AttachedBoat(PurchasableBoat boat)
        {
            Transform root = boat.transform;
            foreach (var joint in boat.GetComponentsInChildren<Joint>(true))
            {
                var other = joint && joint.connectedBody ? joint.connectedBody.GetComponentInParent<PurchasableBoat>() : null;
                if (other && other != boat) return Hooked(other);
            }
            var objects = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentObjects() : null;
            if (objects != null)
                foreach (var saveable in objects)
                {
                    var other = saveable ? saveable.GetComponent<PurchasableBoat>() : null;
                    if (!other || other == boat || other.isHouse) continue;
                    foreach (var joint in other.GetComponentsInChildren<Joint>(true))
                        if (joint && joint.connectedBody && joint.connectedBody.transform.IsChildOf(root)) return Hooked(other);
                }
            return Compat.Dinghies.Stowed(boat) ? "Unhook the cutter first." : null;
        }

        private static string Hooked(PurchasableBoat other) =>
            ShipTypes.Clean(other.name) == "DNG Cutter" ? "Unhook the cutter first." : "Untie the other boat first.";

        internal static IEnumerator Store(Shipyard yard, ShipyardInfo info, PurchasableBoat boat)
        {
            Storing = true;
            for (float started = Time.realtimeSinceStartup; !SlideOver(started);) yield return null;
            Storing = false;
            int index = boat ? Ships.IndexOf(boat) : -1;
            if (!boat || GameState.currentShipyard != yard || yard.GetCurrentBoat() != boat.gameObject || index <= 0)
            {
                Notify.Show(StoreCancelled);
                Log.Info("Storing " + (index > 0 ? Ships.NameOf(index) : "a ship") + " was cancelled: the shipyard no longer held it when its slide ended.");
                yield break;
            }
            int slot = Parking.FreeSlot(State.Save.stored);
            if (slot < 0) { Notify.Show(FieldFull); yield break; }
            string name = Ships.NameOf(index);
            var record = new StoredShip
            {
                saveIndex = index, shipyard = info.Name, slot = slot, dayStored = GameClock.Day,
                lengthM = LengthOf(boat, Ships.Describe(index, boat).Hull), feeUnits = Fees.DailyUnits(boat.price),
            };
            bool packed = packedInMenu.Remove(index);
            yard.DischargeShip();
            if (GameState.currentShipyard == yard)
            {
                if (packed) packedInMenu.Add(index);
                Notify.Show(StoreCancelled);
                Log.Info("Storing " + name + " was cancelled: the shipyard didn't let it go (its slide still ran).");
                yield break;
            }
            yield return null;
            var items = boat.GetComponent<BoatLocalItems>();
            record.massLb = Weights.ShipMass(boat);
            record.cargoUnits = GameAccess.PackCargo(items, out record.cargoLb);
            LogCrates("store", index, items);
            ForgetBoat(boat.transform);
            State.Save.stored.Add(record);
            Log.Info("Stored " + name + " (save index " + index + ") at " + info.Name + ", slot " + slot + ", cargo worth " + record.cargoUnits + " units, " +
                Weights.Text(record.massLb, record.cargoLb) + ".");
            yield return Teleporter.Move(boat, Parking.World(State.Save.parkingField, slot), Parking.Heading, false);
        }

        internal const string StoreCancelled = "Storing was cancelled.", FieldFull = "The storage field is full.";

        private const float SlideSeconds = 2.5f, SlideRealLimit = 30f;
        private static float admittedAt = float.MinValue;

        internal static void Admitted() => admittedAt = Time.time;

        internal static bool SlideOver(float startedReal) => Time.time >= admittedAt + SlideSeconds || Time.realtimeSinceStartup >= startedReal + SlideRealLimit;

        internal static void ForgetBoat(Transform root)
        {
            if (GameState.lastBoat == root) GameState.lastBoat = null;
            if (GameState.lastOwnedBoat == root) GameState.lastOwnedBoat = null;
        }

        internal static string RefusalToTakeOut(Shipyard yard, ShipyardInfo info, StoredShip record)
        {
            if (record.shipyard != info.Name) return "Take it out at\n" + record.shipyard + ".";
            string bound = BoundToFleet(record);
            if (bound != null) return bound;
            var transport = Transport.RecordOf(record.saveIndex);
            if (transport != null) return transport.tow ? "It is under tow." : "It is booked for transport.";
            if (GameState.currentShipyard) return "The shipyard is busy.";
            if (Shipyards.BoatsInArea(yard).Count > 0) return "The shipyard must be empty.";
            string release = Sailing.Voyages.ReleaseRefusal(info);
            if (release != null) return release;
            var copy = CopyEngine.RecordOfIndex(record.saveIndex);
            if (copy != null && !copy.spawned) return CopyEngine.CanSpawn(copy) ? null : "This ship can't be\nbuilt right now.";
            return Ships.BoatOf(record.saveIndex) ? null : "This ship can't be found.";
        }

        internal sealed class Sale
        {
            internal int Currency, Ship, Cargo, Due, Net;
        }

        internal static Sale SaleOf(StoredShip record, int currency)
        {
            var copy = CopyEngine.RecordOfIndex(record.saveIndex);
            float rate = Money.Rate(currency);
            var sale = new Sale
            {
                Currency = currency, Ship = Fees.SaleShip(copy != null ? Orders.Price(copy.hull) : 0, rate),
                Cargo = Fees.SaleCargo(record.cargoUnits, rate), Due = FeeDue(record, currency),
            };
            sale.Net = Fees.SaleNet(sale.Ship, sale.Cargo, sale.Due);
            return sale;
        }

        internal const string NotSellable = "Only ships the shipyards\nbuilt can be sold.";

        internal const string FinancedAboard = "Sell or open financed\ncargo first.";

        internal static string RefusalToSell(ShipyardInfo info, StoredShip record)
        {
            if (record.shipyard != info.Name) return "Sell it at\n" + record.shipyard + ".";
            string bound = BoundToFleet(record);
            if (bound != null) return bound;
            if (Transport.RecordOf(record.saveIndex) != null) return "It is booked for transport.";
            if (CopyEngine.RecordOfIndex(record.saveIndex) == null) return NotSellable;
            return HoldsFinanced(record.saveIndex) ? FinancedAboard : null;
        }

        internal static bool HoldsFinanced(int index) => Holds(index, Compat.EconomyOverhaul.IsFinanced);

        internal static bool Sell(ShipyardInfo info, StoredShip record, Sale sale)
        {
            string refusal = RefusalToSell(info, record);
            if (refusal != null) { Notify.Show(refusal); return false; }
            if (sale.Net < 0 && !Money.Pay(sale.Currency, -sale.Net)) return false;
            int index = record.saveIndex;
            string name = Ships.NameOf(index);
            var copy = CopyEngine.RecordOfIndex(index);
            State.Save.stored.Remove(record);
            CopyEngine.Retire(copy);
            State.Save.names.RemoveAll(n => n.saveIndex == index);
            Money.Receive(sale.Currency, sale.Net);
            Notify.Show("Sold " + name + ".");
            Log.Info(name + " sold at " + info.Name + ": ship " + sale.Ship + ", cargo " + sale.Cargo + ", fee due " + sale.Due + ", net " + sale.Net + " " + Money.Short[sale.Currency] + ".");
            return true;
        }

        internal static int FleetRegion(ShipyardInfo info) => info == null || info.OldChronian ? -1 : info.Currency;

        internal static readonly string[] RegionNames = { "Al'Ankh", "Emerald", "Aestrin" };

        internal static bool FleetOffered(ShipyardInfo info, StoredShip record)
        {
            if (record == null || BoundToFleet(record) != null || record.shipyard != info.Name || !Compat.EconomyOverhaul.FleetKnown) return false;
            var copy = CopyEngine.RecordOfIndex(record.saveIndex);
            int hull = FleetHull(record.saveIndex, copy);
            if (hull < 0 || copy == null && !Compat.EconomyOverhaul.KeptKnown) return false;
            int region = FleetRegion(info);
            return region >= 0 && Compat.EconomyOverhaul.FleetRefusal(region, hull) == null;
        }

        internal static int FleetHull(int saveIndex, CopyRecord copy) =>
            copy != null ? copy.hull : Array.IndexOf(ShipTypes.VanillaHulls, saveIndex) >= 0 ? saveIndex : -1;

        internal static bool Trading(StoredShip record) => record != null && record.fleetTrader != 0;

        internal static bool Held(StoredShip record) => record != null && record.heldFor != 0;

        internal static string BoundToFleet(StoredShip record) => Trading(record) ? InFleet : Held(record) ? HeldForTrader : null;

        internal const string NotFleetable = "Only ships the shipyards\nbuilt can trade.";
        internal const string NotGameHull = "Only the game's own\nhulls can trade.";
        internal const string InFleet = "It trades in the\nfleet.";
        internal const string HeldForTrader = "A trader is moving\nto this ship.";
        internal const string ItemsAboard = "Take every item off\nthe ship first.";
        internal const string RigUnread = "The ship's rig\ncan't be read.";
        internal const string FleetFailed = "The ship couldn't join\nthe trade fleet.";

        internal static string RefusalToFleet(ShipyardInfo info, StoredShip record)
        {
            if (record.shipyard != info.Name) return "Add it at\n" + record.shipyard + ".";
            string refusal = BoundToFleet(record) ?? RefusalToJoin(record);
            if (refusal != null) return refusal;
            var parked = Ships.BoatOf(record.saveIndex);
            string sails = parked ? Compat.EconomyOverhaul.FleetSailRefusal(parked.gameObject) : null;
            if (sails != null) return Notify.Wrap(sails);
            int region = FleetRegion(info);
            if (region < 0 || !Compat.EconomyOverhaul.FleetKnown) return "Not available";
            return Notify.Wrap(Compat.EconomyOverhaul.FleetRefusal(region, FleetHull(record.saveIndex, CopyEngine.RecordOfIndex(record.saveIndex))));
        }

        internal static string RefusalToJoin(StoredShip record, HashSet<int> laden = null)
        {
            int index = record.saveIndex;
            if (Transport.RecordOf(index) != null) return "It is booked for transport.";
            var copy = CopyEngine.RecordOfIndex(index);
            if (FleetHull(index, copy) < 0) return NotGameHull;
            if (copy == null && !Compat.EconomyOverhaul.KeptKnown) return NotFleetable;
            if (Compat.EconomyOverhaul.IsPledged(index)) return "Repay the loan first.";
            if (laden != null) return laden.Contains(index) ? ItemsAboard : null;
            if (HoldsFinanced(index)) return FinancedAboard;
            return HoldsItems(index) ? ItemsAboard : null;
        }

        internal static HashSet<int> ShipsWithItems(List<StoredShip> stored)
        {
            var laden = new HashSet<int>();
            var prefabs = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentPrefabs() : null;
            if (prefabs != null)
                foreach (var prefab in prefabs)
                    if (prefab) laden.Add(prefab.GetParentObject());
            foreach (var record in stored)
                if (HoldsPacked(record.saveIndex, null)) laden.Add(record.saveIndex);
            return laden;
        }

        internal static bool HoldsItems(int index) => Holds(index, null);

        private static bool Holds(int index, Func<int, bool> which)
        {
            foreach (var prefab in Aboard(index)) if (which == null || which(prefab.instanceId)) return true;
            return index > 0 && HoldsPacked(index, which);
        }

        internal static IEnumerable<SaveablePrefab> Aboard(int index)
        {
            var prefabs = index > 0 && SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentPrefabs() : null;
            if (prefabs == null) yield break;
            foreach (var prefab in prefabs) if (prefab && prefab.GetParentObject() == index) yield return prefab;
        }

        private static bool HoldsPacked(int index, Func<int, bool> which)
        {
            var boat = Ships.BoatOf(index);
            var items = boat ? boat.GetComponent<BoatLocalItems>() : null;
            var cached = items ? items.GetCachedItems() : null;
            if (cached != null)
                foreach (var data in cached)
                    if (data != null && (which == null || which(data.instanceId))) return true;
            return false;
        }

        internal static bool AddToFleet(ShipyardInfo info, StoredShip record, int currency, int due)
        {
            string refusal = RefusalToFleet(info, record);
            if (refusal != null) { Notify.Show(refusal); return false; }
            int index = record.saveIndex;
            var copy = CopyEngine.RecordOfIndex(index);
            int hull = FleetHull(index, copy);
            string name = Ships.NameOf(index);
            string rig = RigToJoin(index, copy);
            if (rig == null) { Notify.Show(RigUnread); Log.Warn(name + "'s rig couldn't be read for the trade fleet; it stays stored."); return false; }
            if (rig.Length == 0) rig = null;
            if (due > 0 && !Money.Pay(currency, due)) return false;
            int id = copy != null ? Compat.EconomyOverhaul.FleetAdd(FleetRegion(info), hull, name, rig)
                : Compat.EconomyOverhaul.FleetAddKept(FleetRegion(info), hull, name, rig, index);
            if (id < 0)
            {
                Money.Refund(currency, due);
                Notify.Show(FleetFailed);
                Log.Warn(name + " was not added to the trade fleet (EconomyOverhaul's " + (copy != null ? "Add" : "AddKept") + " gave -1); it stays stored, the fee given back.");
                return false;
            }
            EnterFleet(record, copy, id, CopyEngine.Retire);
            if (copy == null)
            {
                Log.Info(name + " joined the trade fleet from " + info.Name + " as EconomyOverhaul's trader " + id + ", kept in storage (slot " + record.slot +
                    ") off the ship list until it leaves the fleet: hull " + hull + ", fee due " + due + " " + Money.Short[currency] + ", rig \"" + rig.TrimEnd('\n').Replace("\n", " | ") + "\".");
                return true;
            }
            Log.Info(name + " joined the trade fleet from " + info.Name + " as EconomyOverhaul's trader " + id + ": hull " + hull + ", fee due " + due + " " +
                Money.Short[currency] + ", rig " + (rig == null ? "none (never built: its hull's stock rig)" : "\"" + rig.TrimEnd('\n').Replace("\n", " | ") + "\"") + ".");
            return true;
        }

        internal static string RigToJoin(int index, CopyRecord copy)
        {
            var boat = Ships.BoatOf(index);
            if (!boat) return copy != null ? "" : null;
            string rig = Compat.EconomyOverhaul.FleetRig(boat.gameObject);
            return string.IsNullOrEmpty(rig) ? null : rig;
        }

        internal static void EnterFleet(StoredShip record, CopyRecord copy, int trader, Action<CopyRecord, string> retire)
        {
            record.heldFor = 0;
            if (copy == null)
            {
                record.fleetTrader = trader;
                record.dayStored = GameClock.Day;
                return;
            }
            State.Save.stored.Remove(record);
            retire(copy, "joined the trade fleet");
            State.Save.names.RemoveAll(n => n.saveIndex == record.saveIndex);
        }

        internal static IEnumerator TakeOut(Shipyard yard, ShipyardInfo info, StoredShip record)
        {
            int due = FeeDue(record, yard.region);
            if (!Money.Pay(yard.region, due)) yield break;
            Transform target = yard.editedShipPosition;
            PurchasableBoat boat;
            var copy = CopyEngine.RecordOfIndex(record.saveIndex);
            if (copy != null && !copy.spawned)
            {
                boat = CopyEngine.Spawn(copy, target.position, target.rotation);
                if (!boat) { Money.Refund(yard.region, due); yield break; }
                State.Save.stored.Remove(record);
            }
            else
            {
                boat = Ships.BoatOf(record.saveIndex);
                if (!boat) { Money.Refund(yard.region, due); yield break; }
                State.Save.stored.Remove(record);
                if (!boat.gameObject.activeSelf) boat.gameObject.SetActive(true);
                if (GameAccess.KeepPacked(boat.GetComponent<BoatLocalItems>())) packedInMenu.Add(record.saveIndex);
                yield return Teleporter.Move(boat, target.position, target.rotation, true);
            }
            GameAccess.RefreshHorizon(boat);
            Rerig(boat);
            Log.Info("Took out " + Ships.NameOf(record.saveIndex) + " at " + info.Name + ".");
            yield return new WaitForFixedUpdate();
            bool admitted = Admit(yard, boat, Ships.NameOf(record.saveIndex));
            if (!admitted) Notify.Show(AdmitFailed);
            Plugin.Instance.StartCoroutine(UnpackAfterSlide(boat, record.saveIndex, admitted ? null : yard));
        }

        internal const string AdmitFailed = "The shipyard couldn't\ntake the ship in. It is\nreleased here.";

        internal static bool Admit(Shipyard yard, PurchasableBoat boat, string name)
        {
            bool admitted = GameState.currentShipyard != null || GameAccess.ActivateDocuments(yard, boat.gameObject);
            if (!admitted && GameState.currentShipyard == null)
            {
                Log.Warn("The documents click didn't admit " + name + "; admitting it directly.");
                admitted = GameAccess.AdmitShip(yard, boat.gameObject);
            }
            if (admitted) return true;
            Admitted();
            GameAccess.CloseHalfAdmit(yard);
            return false;
        }

        private static IEnumerator UnpackAfterSlide(PurchasableBoat boat, int index, Shipyard release)
        {
            bool packed = packedInMenu.Contains(index);
            for (float started = Time.realtimeSinceStartup; !SlideOver(started);) yield return null;
            if (release && boat && !(GameState.currentShipyard && GameState.currentShipyard.GetCurrentBoat() == boat.gameObject))
                GameAccess.ReleaseShip(release, boat.transform);
            while (boat && GameState.currentShipyard) yield return null;
            if (packed && !packedInMenu.Remove(index) || !boat) yield break;
            if (GameAccess.UnpackWhenNear(boat.GetComponent<BoatLocalItems>())) boat.GetComponent<Rigidbody>().isKinematic = true;
            GameAccess.RefreshHorizon(boat);
            if (!Log.Verbose) yield break;
            yield return new WaitForSecondsRealtime(3f);
            if (boat) LogCrates("take-out", Ships.IndexOf(boat), boat.GetComponent<BoatLocalItems>());
        }

        internal static void Rerig(PurchasableBoat boat)
        {
            try
            {
                var customization = boat.GetComponent<SaveableBoatCustomization>();
                if (customization) customization.LoadData(customization.GetData());
            }
            catch (Exception e) { Log.Warn("Rebuilding the rig failed: " + e.Message); }
            ResetJibs(boat);
        }

        internal static void ResetJibs(PurchasableBoat boat)
        {
            var refs = boat ? boat.GetComponent<BoatRefs>() : null;
            if (!refs || refs.masts == null) return;
            foreach (var mast in refs.masts)
            {
                if (!mast || mast.sails == null) continue;
                foreach (var sail in mast.sails)
                {
                    var jib = sail ? sail.GetComponent<JibAngleMaster>() : null;
                    if (jib) jib.ResetHingeRestingRot();
                }
            }
        }
    }

    public static class FleetMoveApi
    {
        internal const string NotStored = "The ship is no longer in storage";
        internal const string NoOffice = "Ships stored at this yard can't join";
        internal const string FeeChanged = "The storage fee has changed";
        internal const string CantHold = "The ship can't be held in storage";
        internal const string NoTrader = "No trader to move";

        public static string[] Ready(int region)
        {
            FleetKeeping.Check();
            var stored = State.Save.stored;
            return Lines(stored, region, Storage.ShipsWithItems(stored), Storage.RigToJoin);
        }

        public static string Check(int saveIndex, int fee) => Refusal(Storage.RecordOf(saveIndex), fee);

        public static string Hold(int saveIndex, int fee, int trader) => Shown(HoldFor(saveIndex, fee, trader));

        public static string Join(int saveIndex, int fee, int trader) => Shown(JoinAs(saveIndex, fee, trader, CopyEngine.Retire));

        private static string Shown(string refusal)
        {
            if (refusal == null && Board.IsOpen) Board.Instance.Refresh();
            return refusal;
        }

        internal static string HoldFor(int saveIndex, int fee, int trader)
        {
            if (trader <= 0) return NoTrader;
            if (!Compat.EconomyOverhaul.MovingKnown) return CantHold;
            var record = Storage.RecordOf(saveIndex);
            string refusal = Refusal(record, fee) ?? Pay(record, fee);
            if (refusal != null) return refusal;
            record.heldFor = trader;
            Log.Info(Ships.NameOf(saveIndex) + " (save index " + saveIndex + ") is held at " + record.shipyard + " for EconomyOverhaul's trader " + trader +
                ", who moves to it after the next sale: fee paid " + Amount(record, fee) + ", none counted while it is held.");
            return null;
        }

        internal static string JoinAs(int saveIndex, int fee, int trader, Action<CopyRecord, string> retire)
        {
            if (trader <= 0) return NoTrader;
            var record = Storage.RecordOf(saveIndex);
            bool held = Storage.Held(record) && fee == 0;
            string refusal = held ? OneLine(Storage.RefusalToJoin(record)) : Refusal(record, fee) ?? Pay(record, fee);
            if (refusal != null) return refusal;
            var copy = CopyEngine.RecordOfIndex(saveIndex);
            string name = Ships.NameOf(saveIndex), from = record.shipyard, paid = Amount(record, fee);
            Storage.EnterFleet(record, copy, trader, retire);
            Log.Info(name + " (save index " + saveIndex + ") joined the trade fleet from " + from + " as EconomyOverhaul's trader " + trader + ", moved to from the office: " +
                (held ? "it was held, its fee paid then" : "fee paid " + paid) + (copy != null ? "; it left storage." : "; kept in storage off the ship list until it leaves the fleet."));
            return null;
        }

        internal static string[] Lines(List<StoredShip> stored, int region, HashSet<int> laden, Func<int, CopyRecord, string> rigOf)
        {
            var lines = new List<string>();
            if (region < 0) return lines.ToArray();
            foreach (var record in stored)
            {
                var info = Shipyards.ByName(record.shipyard);
                if (Storage.FleetRegion(info) != region || Storage.BoundToFleet(record) != null || Storage.RefusalToJoin(record, laden) != null) continue;
                int index = record.saveIndex;
                var copy = CopyEngine.RecordOfIndex(index);
                string rig = rigOf(index, copy);
                if (rig == null) continue;
                lines.Add(string.Join("\t", new[]
                {
                    Number(index), Ships.NameOf(index).Replace('\t', ' '), Number(Storage.FleetHull(index, copy)), info.Name,
                    Number(Storage.FeeDue(record, info.Currency)), Number(info.Currency), copy != null ? "0" : "1", rig,
                }));
            }
            return lines.ToArray();
        }

        internal static string Refusal(StoredShip record, int fee)
        {
            if (record == null) return NotStored;
            var info = Shipyards.ByName(record.shipyard);
            if (Storage.FleetRegion(info) < 0) return NoOffice;
            string refusal = Storage.BoundToFleet(record) ?? Storage.RefusalToJoin(record);
            if (refusal != null) return OneLine(refusal);
            if (Storage.FeeDue(record, info.Currency) != fee) return FeeChanged;
            return fee > 0 && (PlayerGold.currency == null || PlayerGold.currency[info.Currency] < fee) ? NotEnough(info.Currency) : null;
        }

        internal static string NotEnough(int coin) => "Not enough " + Money.Short[coin] + " for the storage fee";

        internal static string OneLine(string text) => text?.Replace('\n', ' ').TrimEnd('.');

        private static string Pay(StoredShip record, int fee)
        {
            int coin = Shipyards.ByName(record.shipyard).Currency;
            return fee > 0 && !Money.Pay(coin, fee) ? NotEnough(coin) : null;
        }

        private static string Amount(StoredShip record, int fee) => fee + " " + Money.Short[Shipyards.ByName(record.shipyard).Currency];

        private static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static class FleetKeeping
    {
        private const float CheckEvery = 60f;
        private static float nextCheck;

        internal enum ShipNow { Owned, ForSaleInSlot, ForSaleAway }

        internal static void Tick()
        {
            if (Time.unscaledTime < nextCheck) return;
            nextCheck = Time.unscaledTime + CheckEvery;
            Check();
        }

        internal static void Check()
        {
            if (State.Off || !State.Save.stored.Exists(r => Storage.BoundToFleet(r) != null)) return;
            var released = Release(State.Save, Compat.EconomyOverhaul.FleetMoving, GameClock.Day);
            if (released.Count > 0)
            {
                Log.Info("No longer held for the trade fleet: " + string.Join(", ", released.ConvertAll(r => Named(r.saveIndex) + " at " + r.shipyard).ToArray()) +
                    " (no trader of EconomyOverhaul moves to " + (released.Count == 1 ? "it" : "them") + " any more); storage fee from day " + GameClock.Day + ".");
                Notify.Later(Released(Ships.NameOf(released[0].saveIndex), released.Count, released[0].shipyard));
            }
            var freed = Free(State.Save, Compat.EconomyOverhaul.FleetKept, Now, GameClock.Day, out var dropped);
            if (dropped.Count > 0)
                Log.Info("Left the trade fleet with its trader, no longer the player's: " + string.Join(", ", dropped.ConvertAll(Named).ToArray()) +
                    " (EconomyOverhaul put " + (dropped.Count == 1 ? "it" : "them") + " back on sale where first sold); the storage record dropped, its slot free.");
            if (freed.Count > 0)
            {
                var first = State.Save.stored.Find(s => s.saveIndex == freed[0]);
                var names = freed.ConvertAll(Ships.NameOf);
                Log.Info("Left the trade fleet, back on the ship list: " + string.Join(", ", names.ToArray()) + " (EconomyOverhaul's fleet no longer keeps " +
                    (freed.Count == 1 ? "it" : "them") + "; nothing paid, storage fee from day " + GameClock.Day + ").");
                Notify.Later(Freed(names[0], freed.Count, first != null ? first.shipyard : ""));
            }
            if ((released.Count > 0 || freed.Count > 0 || dropped.Count > 0) && Board.IsOpen) Board.Instance.Refresh();
        }

        private static string Named(int index) => Ships.NameOf(index) + " (save index " + index + ")";

        internal static ShipNow Now(StoredShip record)
        {
            var boat = Ships.BoatOf(record.saveIndex);
            var saveable = boat ? boat.GetComponent<SaveableObject>() : null;
            if (!saveable || saveable.extraSetting) return ShipNow.Owned;
            return record.slot >= 0 && Parking.InSlot(boat.transform.position - Parking.Offset, State.Save.parkingField, record.slot)
                ? ShipNow.ForSaleInSlot : ShipNow.ForSaleAway;
        }

        internal static List<int> Free(ShipwrightSave save, Func<int, int> kept, Func<StoredShip, ShipNow> now, int today, out List<int> dropped)
        {
            var freed = new List<int>();
            dropped = new List<int>();
            for (int i = 0; i < save.stored.Count; i++)
            {
                var record = save.stored[i];
                if (!Storage.Trading(record) || kept(record.saveIndex) != 0) continue;
                var ship = now(record);
                if (ship == ShipNow.ForSaleInSlot) continue;
                int index = record.saveIndex;
                if (ship == ShipNow.ForSaleAway)
                {
                    save.stored.RemoveAt(i);
                    i--;
                    save.names.RemoveAll(n => n.saveIndex == index);
                    CacheFrames.Forget(save, index);
                    dropped.Add(index);
                    continue;
                }
                record.fleetTrader = 0;
                record.dayStored = today;
                freed.Add(index);
            }
            return freed;
        }

        internal static List<StoredShip> Release(ShipwrightSave save, Func<int, int> moving, int today)
        {
            var released = new List<StoredShip>();
            foreach (var record in save.stored)
            {
                if (!Storage.Held(record) || moving(record.saveIndex) != 0) continue;
                record.heldFor = 0;
                record.dayStored = today;
                released.Add(record);
            }
            return released;
        }

        internal static string Released(string ship, int count, string yard) =>
            count == 1 ? ship + " is no longer\nheld: stored at\n" + yard + "." : count + " ships are no longer\nheld: back in storage.";

        internal static string Freed(string ship, int count, string yard) =>
            count == 1 ? ship + " left the\ntrade fleet: stored\nat " + yard + "." : count + " ships left the\ntrade fleet: back\nin storage.";
    }

    [HarmonyPatch(typeof(Recovery), nameof(Recovery.RecoverPlayer))]
    internal static class RecoveryStartPatch
    {
        private static void Prefix()
        {
            if (GameState.lastOwnedBoat && Storage.IsAway(GameState.lastOwnedBoat)) GameState.lastOwnedBoat = null;
        }
    }

    [HarmonyPatch(typeof(Recovery), "FindClosestBoat")]
    internal static class RecoveryClosestBoatPatch
    {
        private static void Postfix(ref Transform __result)
        {
            if (!__result || !Storage.IsAway(__result)) return;
            __result = null;
            float best = float.MaxValue;
            var objects = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentObjects() : null;
            if (objects != null && Refs.observerMirror)
                foreach (var saveable in objects)
                {
                    if (!saveable || !saveable.extraSetting || !saveable.GetComponent<BoatRefs>() || Storage.IsAway(saveable.sceneIndex)) continue;
                    float distance = Vector3.Distance(saveable.transform.position, Refs.observerMirror.transform.position);
                    if (distance < best) { best = distance; __result = saveable.transform; }
                }
            if (!__result)
            {
                Log.Warn("Rescue: every ship is stored or on its way; the player is rescued without a ship.");
                GameAccess.SetBoatRecovered();
            }
        }
    }

    internal sealed class MenuButton : GoPointerButton
    {
        internal Action Clicked;

        public override void OnActivate()
        {
            if (UISoundPlayer.instance) UISoundPlayer.instance.PlayUISound(UISounds.buttonHover, 0.33f, 3f);
            try { Clicked?.Invoke(); }
            catch (Exception e) { Log.Error("Store ship failed: " + e); }
        }
    }

    internal sealed class StoreShipMenu : MonoBehaviour
    {
        private static StoreShipMenu instance;
        private static bool failed;
        private GameObject button, card;
        private TextMesh cardText;
        private Renderer buttonPlate;
        private Material buttonMaterial;
        private GameObject confirmingShip;
        private Transform exit;
        private bool placementLogged;

        internal const string FreeCard = "No storage fee at your\ntrade office's wharf.";

        private static readonly Vector3 BuiltAt = new Vector3(-11.57f, 8.895f, 10.15f);
        private const float Gap = 0.15f;

        internal static void Ensure()
        {
            if (instance || failed) return;
            var ui = ShipyardUI.instance;
            var menu = GameAccess.ShipyardMenu(ui);
            if (!menu && ui) { var child = ui.transform.Find("UI"); menu = child ? child.gameObject : null; }
            if (!menu) { Log.Error("Store ship: the shipyard menu was not found."); return; }
            var holder = new GameObject("Shipwright store ship") { layer = menu.layer };
            holder.transform.SetParent(menu.transform, false);
            var built = holder.AddComponent<StoreShipMenu>();
            try
            {
                built.Build(menu.transform);
                instance = built;
            }
            catch (Exception e)
            {
                failed = true;
                Object.Destroy(holder);
                Log.Error("Store ship: building the button failed: " + e);
            }
        }

        private void Build(Transform menu)
        {
            exit = menu.Find("shipyard ui button exit");
            button = Clone(exit, transform, BuiltAt, new Vector3(2.886384f, 1.604956f, 0.2576f), "Store\nship", OnStoreShip);
            buttonPlate = button.GetComponent<Renderer>();
            buttonMaterial = buttonPlate ? buttonPlate.sharedMaterial : null;
            card = new GameObject("shipwright store confirm") { layer = menu.gameObject.layer };
            card.transform.SetParent(transform, false);
            Clone(menu.Find("panel Current Order/shipyard ui bg"), card.transform, new Vector3(-11.43f, 5.673f, 10.23f), new Vector3(1.52f, 2.08f, 6.6f), null, null);
            var text = Clone(menu.Find("panel Current Order/order text"), card.transform, new Vector3(-13.05f, 5.053f, 9.88f), new Vector3(0.239685f, 0.29545f, 0.1083f), null, null);
            cardText = text.GetComponent<TextMesh>();
            Clone(menu.Find("panel Current Order/shipyard ui button confirm"), card.transform, new Vector3(-12.44f, 4.553f, 9.93f), new Vector3(1.56492f, 0.707785f, 0.2576f), "Store", OnConfirm);
            Clone(menu.Find("panel Current Order/shipyard ui button cancel purchase"), card.transform, new Vector3(-10.34f, 4.553f, 9.93f), new Vector3(1.56492f, 0.707785f, 0.2576f), "Cancel", HideCard);
            card.SetActive(false);
            button.SetActive(false);
        }

        private static GameObject Clone(Transform source, Transform parent, Vector3 position, Vector3 scale, string text, Action clicked)
        {
            if (!source) throw new InvalidOperationException("a shipyard menu part is missing");
            var go = Object.Instantiate(source.gameObject, parent, false);
            go.name = "shipwright " + source.name;
            foreach (var behaviour in go.GetComponentsInChildren<MonoBehaviour>(true))
                if (behaviour && (behaviour is ShipyardButton || behaviour is ShipyardUIOrderText || behaviour.GetType().FullName == "cakeslice.Outline"))
                    Object.DestroyImmediate(behaviour);
            go.transform.localPosition = position;
            go.transform.localScale = scale;
            if (text != null && go.transform.childCount > 0)
            {
                var label = go.transform.GetChild(0).GetComponent<TextMesh>();
                if (label) label.text = text;
            }
            if (clicked != null) go.AddComponent<MenuButton>().Clicked = clicked;
            go.SetActive(true);
            return go;
        }

        private static GameObject CurrentShip => GameState.currentShipyard ? GameState.currentShipyard.GetCurrentBoat() : null;

        private static bool Shown(GameObject ship, out PurchasableBoat boat, out ShipyardInfo info)
        {
            boat = ship ? ship.GetComponent<PurchasableBoat>() : null;
            info = boat ? Shipyards.InfoOf(GameState.currentShipyard) : null;
            return boat && info != null && !State.Off && !boat.isHouse && !Compat.EconomyOverhaul.IsRented(Ships.IndexOf(boat))
                && !Compat.SwappableStaysail.SailMakerOn;
        }

        private void LateUpdate()
        {
            if (!button || !card) return;
            var ship = CurrentShip;
            bool shown = Shown(ship, out _, out _);
            if (shown && !button.activeSelf) PlaceUnderExit();
            if (button.activeSelf != shown) button.SetActive(shown);
            if (card.activeSelf && (!shown || ship != confirmingShip)) HideCard();
        }

        private void PlaceUnderExit()
        {
            if (!exit || !button) return;
            if (!BoxOf(exit, out Vector3 exitMin, out Vector3 exitMax) || !BoxOf(button.transform, out Vector3 ownMin, out Vector3 ownMax)) return;
            var own = button.transform.localPosition;
            var target = own + new Vector3((exitMin.x + exitMax.x) / 2f - (ownMin.x + ownMax.x) / 2f, exitMin.y - Gap - ownMax.y, 0f);
            target.z = own.z;
            button.transform.localPosition = target;
            if (card) card.transform.localPosition = target - BuiltAt;
            if (placementLogged) return;
            placementLogged = true;
            Log.Info("Store ship: Exit shipyard spans " + exitMin.ToString("F2") + " to " + exitMax.ToString("F2") + " in the menu; Store ship placed at " +
                target.ToString("F3") + " (built for " + BuiltAt.ToString("F3") + ").");
        }

        private static bool BoxOf(Transform t, out Vector3 min, out Vector3 max)
        {
            min = max = Vector3.zero;
            var filter = t.GetComponent<MeshFilter>();
            if (!filter || !filter.sharedMesh) return false;
            var b = filter.sharedMesh.bounds;
            min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            for (int i = 0; i < 8; i++)
            {
                var p = TextFit.Corner(t, b, i);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            return true;
        }

        private void OnStoreShip()
        {
            var ship = CurrentShip;
            if (Storage.Storing || !Shown(ship, out var boat, out var info)) return;
            string refusal = Storage.RefusalToStore(boat);
            if (refusal != null) { Notify.Show(refusal); return; }
            int region = GameState.currentShipyard.region;
            int daily = Fees.Coins(Fees.StorageUnits(Fees.DailyUnits(boat.price), Storage.CargoAboard(Ships.IndexOf(boat), boat.GetComponent<BoatLocalItems>())), Money.Rate(region) * Storage.FeeFactor(info));
            cardText.text = "Store " + Ships.NameOf(Ships.IndexOf(boat)) + " at\n" + info.Name + "?\n\n" + (Fees.FreeStorage(info) ? FreeCard
                : Money.Amount(daily) + " " + Money.Names[region] + " a day,\npaid when you take it out.");
            confirmingShip = ship;
            card.SetActive(true);
            if (buttonPlate && ShipyardUI.instance && ShipyardUI.instance.selectedButtonMaterial) buttonPlate.sharedMaterial = ShipyardUI.instance.selectedButtonMaterial;
        }

        private void OnConfirm()
        {
            var ship = CurrentShip;
            var confirming = confirmingShip;
            HideCard();
            if (!Shown(ship, out var boat, out var info) || ship != confirming) return;
            string refusal = Storage.RefusalToStore(boat);
            if (refusal != null) { Notify.Show(refusal); return; }
            Plugin.Instance.StartCoroutine(Storage.Store(GameState.currentShipyard, info, boat));
        }

        private void HideCard()
        {
            if (card) card.SetActive(false);
            confirmingShip = null;
            if (buttonPlate && buttonMaterial) buttonPlate.sharedMaterial = buttonMaterial;
        }

        [HarmonyPatch(typeof(Shipyard), "AdmitShip")]
        internal static class AdmitPatch
        {
            private static void Postfix()
            {
                Storage.Admitted();
                Ensure();
            }
        }
    }

    internal static class LatestMove
    {
        private static readonly Dictionary<int, int> latest = new Dictionary<int, int>();
        private static int count;

        internal static IEnumerator Wrap(IEnumerator move, int ship)
        {
            int number = ++count;
            latest[ship] = number;
            return Run(move, ship, number);
        }

        private static IEnumerator Run(IEnumerator move, int ship, int number)
        {
            try
            {
                while (IsLatest(ship, number) && move.MoveNext()) yield return move.Current;
            }
            finally
            {
                if (IsLatest(ship, number)) latest.Remove(ship);
            }
        }

        private static bool IsLatest(int ship, int number) => latest.TryGetValue(ship, out int last) && last == number;
    }

    [HarmonyPatch(typeof(Shipyard), "MoveShip")]
    internal static class MoveShipPatch
    {
        private static void Postfix(Transform ship, ref IEnumerator __result)
        {
            if (ship && __result != null) __result = LatestMove.Wrap(__result, ship.GetInstanceID());
        }
    }

    internal static class Parking
    {
        internal const int Columns = 35, SlotCount = Columns * Columns;
        internal const float Pitch = 200f, SwitchDistance = 5000f;

        internal static Vector3 Unshifted(int field, int slot)
        {
            int c = slot % Columns, r = slot / Columns;
            return field == 0 ? new Vector3(-99000f - Pitch * c, 0f, 81000f + Pitch * r)
                : new Vector3(279000f + Pitch * c, 0f, -81000f - Pitch * r);
        }

        internal static int FreeSlot(IEnumerable<StoredShip> stored)
        {
            var used = new HashSet<int>();
            foreach (var record in stored) if (record.slot >= 0) used.Add(record.slot);
            for (int slot = 0; slot < SlotCount; slot++) if (!used.Contains(slot)) return slot;
            return -1;
        }

        internal const float SlotReach = Pitch * 0.5f;

        internal static bool InSlot(Vector3 unshifted, int field, int slot)
        {
            Vector3 centre = Unshifted(field, slot);
            float dx = unshifted.x - centre.x, dz = unshifted.z - centre.z;
            return dx * dx + dz * dz < SlotReach * SlotReach;
        }

        internal static Vector3 Offset => FloatingOriginManager.instance ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero;

        internal static Vector3 World(int field, int slot) => Unshifted(field, slot) + Offset;

        internal static readonly Quaternion Heading = Quaternion.identity;

        private static float nextCheck;
        private static bool switching;

        internal static void Tick()
        {
            if (switching || Time.time < nextCheck || !GameState.playing || GameState.currentlyLoading || State.Off) return;
            nextCheck = Time.time + 3f;
            if (!Refs.observerMirror) return;
            Vector3 player = Refs.observerMirror.transform.position - Offset;
            int field = State.Save.parkingField;
            foreach (var record in State.Save.stored)
            {
                if (record.slot < 0) continue;
                Vector3 slot = Unshifted(field, record.slot);
                float dx = slot.x - player.x, dz = slot.z - player.z;
                if (dx * dx + dz * dz < SwitchDistance * SwitchDistance)
                {
                    Plugin.Instance.StartCoroutine(SwitchFields());
                    return;
                }
            }
        }

        private static IEnumerator SwitchFields()
        {
            switching = true;
            try
            {
                try { FleetKeeping.Check(); }
                catch (Exception e) { Log.Warn("Reading the trade fleet before the parking field's switch failed: " + e.Message); }
                int field = 1 - State.Save.parkingField;
                State.Save.parkingField = field;
                Log.Info("The player came near the parking field: stored ships move to the " + (field == 0 ? "main" : "backup") + " field.");
                foreach (var record in State.Save.stored.ToArray())
                {
                    if (record.slot < 0) continue;
                    var boat = Ships.BoatOf(record.saveIndex);
                    if (boat && FleetKeeping.Now(record) == FleetKeeping.ShipNow.Owned) yield return Teleporter.Move(boat, World(field, record.slot), Heading, false);
                }
            }
            finally { switching = false; }
        }
    }

    internal static class Teleporter
    {
        internal static int Running;

        internal static IEnumerator Move(PurchasableBoat boat, Vector3 position, Quaternion rotation, bool near)
        {
            Running++;
            bool moving = true;
            try
            {
                var cache = boat.GetComponent<BoatLocalItems>();
                CacheFrames.KeepIfPacked(CacheFrames.IndexOf(cache), cache, boat.transform.rotation);
                var mooring = boat.GetComponent<BoatMooringRopes>();
                var controller = mooring ? mooring.GetAnchorController() : null;
                if (mooring)
                {
                    mooring.UnmoorAllRopes();
                    if (mooring.anchor && GameAccess.ReleaseAnchor(mooring.anchor))
                        Log.Info(Ships.NameOf(Ships.IndexOf(boat)) + ": its anchor was set; released before the move.");
                    if (controller) controller.ResetAnchor();
                }
                var body = boat.GetComponent<Rigidbody>();
                Hold(body);
                if (body) Plugin.Instance.StartCoroutine(NoInterpolation(body, () => moving));
                yield return Settle();
                Transform anchor = mooring && mooring.anchor ? mooring.anchor.transform : null;
                var anchorBody = anchor ? anchor.GetComponent<Rigidbody>() : null;
                Vector3 anchorLocal = anchor ? boat.transform.InverseTransformPoint(anchor.position) : Vector3.zero;
                Hold(body);
                Place(boat.transform, body, position, boat.transform.rotation);
                if (anchor) Place(anchor, anchorBody, boat.transform.TransformPoint(anchorLocal), anchor.rotation);
                yield return Settle();
                Hold(body);
                Place(boat.transform, body, boat.transform.position, rotation);
                if (anchor)
                {
                    Place(anchor, anchorBody, boat.transform.TransformPoint(anchorLocal), anchor.rotation);
                    if (anchorBody && !anchorBody.isKinematic) anchorBody.velocity = Vector3.zero;
                }
                yield return Settle();
                if (controller) controller.ResetAnchor();
                if (mooring && mooring.anchor && mooring.anchor.IsSet())
                    Log.Warn(Ships.NameOf(Ships.IndexOf(boat)) + ": its anchor is still set after the move.");
                if (anchor && controller)
                    Log.Info(Ships.NameOf(Ships.IndexOf(boat)) + ": its anchor is " + Vector3.Distance(anchor.position, controller.transform.position).ToString("F1") +
                        " m from its line's fitting after the move (kinematic " + (anchorBody && anchorBody.isKinematic) + ").");
                if (near)
                {
                    GameAccess.RefreshHorizon(boat);
                    for (float end = Time.realtimeSinceStartup + 10f; GameAccess.WorldShifting() && Time.realtimeSinceStartup < end;) yield return null;
                    if (GameAccess.ClearStaleShift(boat)) Log.Info(Ships.NameOf(Ships.IndexOf(boat)) + ": a world shift from while it was hidden was given back (RestoreMomentum).");
                }
            }
            finally { moving = false; Running--; }
        }

        private static void Hold(Rigidbody body)
        {
            if (!body) return;
            if (!body.isKinematic) { body.velocity = Vector3.zero; body.angularVelocity = Vector3.zero; }
            body.isKinematic = true;
            body.interpolation = RigidbodyInterpolation.None;
        }

        private static IEnumerator NoInterpolation(Rigidbody body, Func<bool> moving)
        {
            var endOfFrame = new WaitForEndOfFrame();
            float end = Time.realtimeSinceStartup + 30f;
            while (body && moving() && Time.realtimeSinceStartup < end)
            {
                body.interpolation = RigidbodyInterpolation.None;
                yield return endOfFrame;
            }
        }

        private static void Place(Transform transform, Rigidbody body, Vector3 position, Quaternion rotation)
        {
            transform.SetPositionAndRotation(position, rotation);
            if (!body) return;
            body.position = position;
            body.rotation = rotation;
        }

        private static IEnumerator Settle()
        {
            yield return new WaitForFixedUpdate();
            yield return new WaitForFixedUpdate();
            yield return new WaitForEndOfFrame();
            yield return new WaitForEndOfFrame();
        }

        [HarmonyPatch(typeof(Shipyard), "DischargeShip")]
        internal static class DischargePatch
        {
            private static readonly AccessTools.FieldRef<Shipyard, GameObject> CurrentShip = AccessTools.FieldRefAccess<Shipyard, GameObject>("currentShip");

            internal struct Carry
            {
                internal Transform Ship, Anchor;
                internal Vector3 Local;
                internal Quaternion Turn;
            }

            private static void Prefix(Shipyard __instance, out Carry __state)
            {
                __state = default;
                try
                {
                    var ship = CurrentShip(__instance);
                    var mooring = ship ? ship.GetComponent<BoatMooringRopes>() : null;
                    if (!mooring || !mooring.anchor) return;
                    var anchor = mooring.anchor.transform;
                    __state = new Carry { Ship = ship.transform, Anchor = anchor, Local = ship.transform.InverseTransformPoint(anchor.position), Turn = Quaternion.Inverse(ship.transform.rotation) * anchor.rotation };
                }
                catch (Exception e) { Log.Warn("Shipyard exit: noting the anchor failed: " + e.Message); }
            }

            private static void Postfix(Shipyard __instance, Carry __state)
            {
                if (!__state.Ship || !__state.Anchor || CurrentShip(__instance)) return;
                try
                {
                    var anchor = __state.Anchor.GetComponent<Anchor>();
                    var controller = __state.Ship.GetComponent<BoatMooringRopes>().GetAnchorController();
                    if (anchor && anchor.IsSet()) GameAccess.ReleaseAnchor(anchor);
                    if (controller) controller.ResetAnchor();
                    var body = __state.Anchor.GetComponent<Rigidbody>();
                    Place(__state.Anchor, body, __state.Ship.TransformPoint(__state.Local), __state.Ship.rotation * __state.Turn);
                    if (body && !body.isKinematic) { body.velocity = Vector3.zero; body.angularVelocity = Vector3.zero; body.WakeUp(); }
                }
                catch (Exception e) { Log.Warn("Shipyard exit: moving the anchor with the ship failed: " + e.Message); }
            }
        }
    }

    internal static class CacheFrames
    {
        internal static int IndexOf(BoatLocalItems items)
        {
            var saveable = items ? items.GetComponent<SaveableObject>() : null;
            return saveable ? saveable.sceneIndex : 0;
        }

        internal static CacheFrame Of(int index) => index > 0 ? State.Save.cacheFrames.Find(f => f.saveIndex == index) : null;

        private static readonly Dictionary<int, Quaternion> packedByGame = new Dictionary<int, Quaternion>();

        internal static void GamePacked(int index, Quaternion rotation) => packedByGame[index] = rotation;

        internal static void Unpacked(int index) => packedByGame.Remove(index);

        internal static void Packed(int index, Quaternion rotation) => Set(index, true, rotation);

        internal static void KeepIfPacked(int index, BoatLocalItems items, Quaternion rotation)
        {
            if (index <= 0) return;
            bool holds = GameAccess.CacheHoldsItems(items);
            var frame = Of(index);
            if (frame != null && !holds) State.Save.cacheFrames.Remove(frame);
            else if (frame == null && holds) Set(index, true, packedByGame.TryGetValue(index, out var packed) ? packed : rotation);
        }

        internal static void Forget(int index) => Forget(State.Save, index);

        internal static void Forget(ShipwrightSave save, int index) => save.cacheFrames.RemoveAll(f => f.saveIndex == index);

        internal static int FromOlderSave()
        {
            int marked = 0;
            foreach (var record in State.Save.stored) { Set(record.saveIndex, false, Quaternion.identity); marked++; }
            foreach (var transport in State.Save.transports)
                if (!transport.tow && Of(transport.saveIndex) == null) { Set(transport.saveIndex, false, Quaternion.identity); marked++; }
            return marked;
        }

        internal static Quaternion Turned(Quaternion frame, Quaternion now, Quaternion item) => now * Conjugate(frame) * item;

        internal static Quaternion Conjugate(Quaternion q) => new Quaternion(-q.x, -q.y, -q.z, q.w);

        private static void Set(int index, bool known, Quaternion rotation)
        {
            if (index <= 0) return;
            Forget(index);
            State.Save.cacheFrames.Add(new CacheFrame { saveIndex = index, known = known, x = rotation.x, y = rotation.y, z = rotation.z, w = rotation.w });
        }
    }

    [HarmonyPatch(typeof(BoatLocalItems), "CacheItemsOnOutOfRange")]
    internal static class GamePackedPatch
    {
        private static void Postfix(BoatLocalItems __instance) => CacheFrames.GamePacked(CacheFrames.IndexOf(__instance), __instance.transform.rotation);
    }

    [HarmonyPatch(typeof(BoatLocalItems), "SpawnCachedItems")]
    internal static class CacheTurnPatch
    {
        [HarmonyPriority(Priority.High)]
        private static void Prefix(BoatLocalItems __instance)
        {
            try
            {
                int index = CacheFrames.IndexOf(__instance);
                CacheFrames.Unpacked(index);
                var frame = CacheFrames.Of(index);
                if (frame == null) return;
                CacheFrames.Forget(index);
                var cached = __instance.GetCachedItems();
                if (!frame.known || cached == null || cached.Count == 0) return;
                var was = new Quaternion(frame.x, frame.y, frame.z, frame.w);
                var now = __instance.transform.rotation;
                foreach (var data in cached)
                    if (data != null) data.rotation = CacheFrames.Turned(was, now, data.rotation);
                Log.Info(Ships.NameOf(index) + ": its " + cached.Count + " packed item(s) turned " + Quaternion.Angle(was, now).ToString("F2") +
                    " degrees with the ship since they were packed.");
            }
            catch (Exception e) { Log.Warn("Packed items' turn failed (" + e.Message + "); they come back as in vanilla."); }
        }
    }

    [HarmonyPatch(typeof(BoatLocalItems), "SpawnCachedItems")]
    internal static class CrateTakeOut
    {
        private static readonly HashSet<int> takingOut = new HashSet<int>();

        internal static void TakingOut(int index)
        {
            if (index > 0) takingOut.Add(index);
        }

        internal static bool Applies(int index) => Applies(index, takingOut);
        internal static bool Applies(int index, ICollection<int> marked) => index > 0 && (marked.Contains(index) || CopyEngine.RecordOfIndex(index) != null);

        internal enum CrateStep { Insert, Hold, Release }

        internal static CrateStep StepFor(bool crateInWorld, bool crateHasInventory) =>
            !crateInWorld ? CrateStep.Release : crateHasInventory ? CrateStep.Insert : CrateStep.Hold;

        [HarmonyPriority(Priority.High)]
        private static void Prefix(BoatLocalItems __instance, out List<int> __state)
        {
            __state = null;
            try
            {
                var saveable = __instance.GetComponent<SaveableObject>();
                int index = saveable ? saveable.sceneIndex : 0;
                if (!Applies(index)) return;
                takingOut.Remove(index);
                var cached = __instance.GetCachedItems();
                if (cached == null) return;
                foreach (var data in cached)
                    if (data != null && data.crateId != 0) (__state ?? (__state = new List<int>())).Add(data.instanceId);
            }
            catch (Exception e) { Log.Warn("Crate contents: reading the cache failed (" + e.Message + "); its cargo comes back as in vanilla."); }
        }

        private static void Postfix(List<int> __state)
        {
            if (__state == null) return;
            try
            {
                var prefabs = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentPrefabs() : null;
                if (prefabs == null) return;
                var byId = new Dictionary<int, SaveablePrefab>();
                foreach (var prefab in prefabs) if (prefab) byId[prefab.instanceId] = prefab;
                int inserted = 0, held = 0;
                var released = new List<string>();
                string failed = null;
                foreach (int id in __state)
                {
                    try
                    {
                        if (!byId.TryGetValue(id, out var prefab) || prefab.currentCrateId == 0) continue;
                        var item = prefab.GetComponent<ShipItem>();
                        if (!item) continue;
                        SaveablePrefab crateItem = null;
                        bool found = prefab.currentCrateId != id && byId.TryGetValue(prefab.currentCrateId, out crateItem) && crateItem;
                        var crate = found ? crateItem.GetComponent<CrateInventory>() : null;
                        switch (StepFor(found, crate != null))
                        {
                            case CrateStep.Insert: crate.InsertItem(item); inserted++; break;
                            case CrateStep.Hold: if (Hold(item)) held++; break;
                            default: prefab.currentCrateId = 0; released.Add(item.name); break;
                        }
                    }
                    catch (Exception e) { failed = failed ?? e.Message; }
                }
                Log.Debug("Crate contents: " + inserted + " put back into their crates at once, " + held + " held until their crate is ready, " + released.Count +
                    " let go (their crate isn't in the world).");
                if (released.Count > 0) Log.Info("Crate contents: " + released.Count + " item(s) came back without their crate, which isn't in the world, and lie loose: " + string.Join(", ", released.ToArray()) + ".");
                if (failed != null) Log.Warn("Crate contents: putting one back failed (" + failed + "); the game puts it back two frames later.");
            }
            catch (Exception e) { Log.Warn("Crate contents: putting them back failed (" + e.Message + "); the game puts them back two frames later."); }
        }

        private static bool Hold(ShipItem item)
        {
            var body = item.GetItemRigidbody();
            if (!body) return false;
            body.attached = true;
            body.disableCol = true;
            body.inStove = true;
            return true;
        }
    }

    internal sealed partial class Board
    {
        private const string Separator = "  -  ";

        private static string Days(int days) => days + (days == 1 ? " day" : " days");

        internal void ShowShips(int index)
        {
            var entries = Ships.ListFor(info.Name, yard);
            items.Clear();
            int selected = -1;
            for (int i = 0; i < entries.Count; i++)
            {
                var ship = entries[i].Key;
                var facts = entries[i].Value;
                var where = Whereabouts.Decide(facts, info.Name);
                string note = Whereabouts.Note(where, facts);
                int shipIndex = ship.Index;
                items.Add(new BoardItem
                {
                    Text = note.Length == 0 ? ship.Name : ship.Name + Separator + note,
                    Plate = where == Where.ArrivingHere ? parts.Dark : null,
                    Clicked = () => ShowShips(shipIndex),
                });
                if (shipIndex == index) selected = i;
            }
            if (selected < 0 && entries.Count > 0) selected = 0;
            SetTabs(BoardTab.Ships);
            ShowList(BoardList.Ships, selected, true, "close", () => Close());
            if (selected < 0)
            {
                BeginPage(() => ShowShips(-1));
                page.Title("Ship list", false);
                page.Block(BoardPage.Left, 0.70f, "Your ships:", "none yet");
                return;
            }
            ShipPage(entries[selected].Key, entries[selected].Value);
        }

        private void ShipPage(OwnedShip ship, ShipFacts facts)
        {
            int index = ship.Index;
            BeginPage(() => ShowShips(index));
            NameTitle(() => Ships.NameOf(index), () => ShipNames.Typed(State.Save, index), name => ShipNames.SetTyped(State.Save, index, name));
            var where = Whereabouts.Decide(facts, info.Name);
            var record = Storage.RecordOf(index);
            var transport = Transport.RecordOf(index);
            if (transport != null && transport.tow)
            {
                TowTripPage(transport);
                if (SellsPlates) page.MainButton("Name plate", () => ShowStyles(index));
                return;
            }
            switch (where)
            {
                case Where.StoredHere: StoragePage(ship, record); break;
                case Where.LeavingHere: TripPage(transport, false); break;
                case Where.ArrivingHere: TripPage(transport, true); break;
                case Where.StoredElsewhere:
                    if (transport != null) { TripPage(transport, false); break; }
                    page.Block(BoardPage.Left, 0.64f, Whereabouts.Label(where, facts), Whereabouts.Value(where, facts));
                    var small = new Vector3(0.7f, 0.7f, 1f);
                    page.Button("Transport", new Vector3(0.49f, -0.602f, 0.639f), small, () => ShowDestinations(index, null, false));
                    if (SellsPlates) page.Button("Name plate", new Vector3(0f, -0.602f, 0.639f), small, () => ShowStyles(index));
                    break;
                default:
                    page.Block(BoardPage.Left, 0.64f, Whereabouts.Label(where, facts), Whereabouts.Value(where, facts));
                    var buttons = new Vector3(0.7f, 0.7f, 1f);
                    if (ship.Boat && transport == null)
                        page.Button("Transport", new Vector3(0.49f, -0.602f, 0.639f), buttons, () => ShowTowDestinations(index, null, false));
                    if (SellsPlates) page.Button("Name plate", new Vector3(0f, -0.602f, 0.639f), buttons, () => ShowStyles(index));
                    break;
            }
        }

        private bool SellsPlates => !info.Wharf;

        private void StoragePage(OwnedShip ship, StoredShip record)
        {
            int currency = yard.region;
            int daily = Storage.DailyFee(record, currency);
            int due = Storage.FeeDue(record, currency);
            page.Block(BoardPage.Left, 0.64f, "Stored since:", "day " + record.dayStored);
            page.Block(BoardPage.Left, 0.41f, "Storage days:", Days(Storage.Days(record)));
            bool held = Storage.Held(record);
            if (Fees.FreeStorage(record.shipyard)) page.Block(BoardPage.Left, 0.18f, "Storage fee:", "Free");
            else if (held) page.Block(BoardPage.Left, 0.18f, "Storage fee:", "Paid");
            else page.Block(BoardPage.Left, 0.18f, "Storage fee:", daily + " " + Money.Short[currency] + " a day", "paid when taken out");
            if (held) page.Block(BoardPage.Right, 0.64f, "Held:", "for a trader", "after the next sale");
            else page.Block(BoardPage.Right, 0.64f, "To take it out:", "empty shipyard", "no other ship in it");
            page.Text(parts.PriceLabel, "Fee due:", new Vector3(BoardPage.Right, 0.36f, 0.6488f), new Vector3(0.010695f, 0.01196f, 0.0104f), BoardPage.AnchorMiddleLeft, BoardPage.AlignLeft);
            page.Text(parts.Price, Money.Amount(due), new Vector3(BoardPage.Right, 0.225f, 0.651f), new Vector3(0.016875f, 0.016875f, 0.0125f), BoardPage.AnchorMiddleLeft, BoardPage.AlignLeft);
            page.Text(parts.Label, Money.Names[currency], new Vector3(BoardPage.Right, 0.117f, 0.648f), new Vector3(0.00782f, 0.009775f, 0.0085f), BoardPage.AnchorMiddleLeft, BoardPage.AlignLeft);
            int index = ship.Index;
            var small = new Vector3(0.7f, 0.7f, 1f);
            page.Button("Transport", new Vector3(0.49f, -0.602f, 0.639f), small, () => ShowDestinations(index, null, false));
            if (SellsPlates) page.Button("Name plate", new Vector3(0f, -0.602f, 0.639f), small, () => ShowStyles(index));
            page.Button("Take out", new Vector3(-0.49f, -0.602f, 0.639f), small, () => TakeOut(index));
            if (CopyEngine.RecordOfIndex(index) != null)
                page.Button("Sell", new Vector3(-0.49f, -0.36f, 0.639f), small, () => SellPage(index, false));
            if (Storage.FleetOffered(info, record)) FleetButton(index);
        }

        private const float FleetWidth = 1.55f, FleetLabel = 0.9f;
        internal const string FleetButtonText = "Add to trade fleet";

        private void FleetButton(int index)
        {
            var button = page.Button(FleetButtonText, new Vector3(0.245f, -0.36f, 0.639f), new Vector3(0.7f * FleetWidth, 0.7f, 1f), () => FleetPage(index, false));
            var label = button ? button.transform.parent.Find("text") : null;
            if (label) label.localScale = new Vector3(label.localScale.x * FleetLabel / FleetWidth, label.localScale.y * FleetLabel, label.localScale.z);
        }

        private void FleetPage(int index, bool confirm)
        {
            var record = Storage.RecordOf(index);
            if (record == null) { ShowShips(index); return; }
            string refusal = Storage.RefusalToFleet(info, record);
            if (refusal != null) { Notify.Show(refusal); ShowShips(index); return; }
            int currency = yard.region, due = Storage.FeeDue(record, currency);
            BeginPage(() => FleetPage(index, confirm));
            page.Title("Add " + Ships.NameOf(index), false);
            page.Block(BoardPage.Left, 0.70f, "Joins:", Storage.RegionNames[Storage.FleetRegion(info)] + " trade office");
            string ask = due > 0 ? "Pay " + Money.Amount(due) + " and add?" : "Add the ship now?";
            bool original = CopyEngine.RecordOfIndex(index) == null;
            var warning = page.Line(0, confirm ? ask : original ? "Back when dismissed." : "Cannot be undone.");
            page.Line(1, original ? "The ship stays" : "The ship will");
            page.Line(2, original ? "in storage." : "leave storage.");
            page.Fee("Storage fee due:", Money.Amount(due), Money.Names[currency]);
            BoardButton main = null;
            main = page.MainButton(confirm ? "Confirm" : "Add", () =>
            {
                if (!confirm)
                {
                    confirm = true;
                    if (warning) warning.text = ask;
                    BoardPage.Relabel(main, "Confirm");
                    return;
                }
                int fresh = Storage.FeeDue(record, currency);
                if (fresh != due) { Notify.Show("The price has changed."); FleetPage(index, true); return; }
                if (Storage.AddToFleet(info, record, currency, fresh)) ShowShips(index);
            });
        }

        private void SellPage(int index, bool confirm)
        {
            var record = Storage.RecordOf(index);
            if (record == null) { ShowShips(index); return; }
            string refusal = Storage.RefusalToSell(info, record);
            if (refusal != null) { Notify.Show(refusal); ShowShips(index); return; }
            var sale = Storage.SaleOf(record, yard.region);
            BeginPage(() => SellPage(index, confirm));
            page.Title("Sell " + Ships.NameOf(index), false);
            string unit = " " + Money.Short[sale.Currency];
            page.Block(BoardPage.Left, 0.70f, "Ship:", Money.Amount(sale.Ship) + unit, "80% of its value");
            page.Block(BoardPage.Left, 0.44f, "Cargo:", Money.Amount(sale.Cargo) + unit, "80% of its value");
            page.Block(BoardPage.Left, 0.18f, "Storage fee due:", Money.Amount(sale.Due) + unit);
            string ask = sale.Net >= 0 ? "Sell for " + Money.Amount(sale.Net) + "?" : "Pay " + Money.Amount(-sale.Net) + " and sell?";
            var warning = page.Line(0, confirm ? ask : "Cannot be undone.");
            page.Fee(sale.Net >= 0 ? "You get:" : "You pay:", Money.Amount((int)Math.Min(int.MaxValue, Math.Abs((long)sale.Net))), Money.Names[sale.Currency]);
            BoardButton main = null;
            main = page.MainButton(confirm ? "Confirm" : "Sell", () =>
            {
                if (!confirm)
                {
                    confirm = true;
                    if (warning) warning.text = ask;
                    BoardPage.Relabel(main, "Confirm");
                    return;
                }
                var fresh = Storage.SaleOf(record, yard.region);
                if (fresh.Net != sale.Net) { Notify.Show("The price has changed."); SellPage(index, true); return; }
                if (Storage.Sell(info, record, fresh)) ShowShips(index);
            });
        }

        private void TakeOut(int index)
        {
            var record = Storage.RecordOf(index);
            if (record == null) { Refresh(); return; }
            string refusal = Storage.RefusalToTakeOut(yard, info, record);
            if (refusal != null) { Notify.Show(refusal); return; }
            int due = Storage.FeeDue(record, yard.region);
            if (PlayerGold.currency == null || PlayerGold.currency[yard.region] < due) { Notify.Show("Not enough money."); return; }
            var target = yard;
            var shipyard = info;
            Close();
            Plugin.Instance.StartCoroutine(Storage.TakeOut(target, shipyard, record));
        }
    }
}
