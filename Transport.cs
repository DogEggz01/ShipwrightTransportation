using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ShipwrightAndTransport
{

    internal static class Transport
    {
        internal const double FindingSailorsHours = 24.0;

        internal static TransportRecord RecordOf(int index) => State.Save.transports.Find(t => t.saveIndex == index);

        internal static bool HasLeft(TransportRecord record) =>
            record.tow ? Tow.PickedUp(record) : record.mode == 1 ? record.phase >= 1 : GameClock.Hours >= record.departHour;

        internal static double ExpectedArrival(TransportRecord record) => ExpectedArrival(record, GameClock.Hours);

        internal static double ExpectedArrival(TransportRecord record, double now) => ExpectedArrival(record, now, Sailing.Voyages.Of(record.saveIndex)?.Job);

        internal static double ExpectedArrival(TransportRecord record, double now, Sailing.VoyageJob live)
        {
            if (record.mode != 1 || record.job == null) return record.arriveHour;
            if (record.phase == 2) return record.storeHour;
            if (OnPaper(record)) return PaperArrival(record);
            double clockHour = live?.clockHour ?? record.job.clockHour, done = live?.done ?? record.job.done;
            double length = live?.length ?? record.job.length, speed = live?.speed ?? record.job.speed;
            double from = Math.Max(now, clockHour);
            if (record.phase == 0 || speed <= 0 || from < record.arriveHour) return record.arriveHour;
            return from + Math.Max(0, length - done) / speed;
        }

        internal const double HeldUpAfterHours = 24;

        internal static bool HeldUp(TransportRecord record, double now) =>
            record != null && record.mode == 1 && !OnPaper(record) && now >= Math.Max(record.departHour, record.goingOnHour) + HeldUpAfterHours;

        internal static bool OnPaper(TransportRecord record) => record != null && record.mode == 1 && record.paperHour >= 0 && record.phase < 2;
        internal static double PaperArrival(TransportRecord record) => Math.Max(record.arriveHour, record.paperHour);

        internal static bool HeldUp(TransportRecord record) => HeldUp(record, GameClock.Hours);

        internal sealed class Quote
        {
            internal ShipyardInfo From, To, OrderedAt;
            internal int Miles, Currency, StorageCurrency, TransportFee, StorageFee;
            internal float Knots;
            internal double Book, Depart, Arrive;
            internal bool FromOtherYard => From != OrderedAt;
            internal bool OneCurrency => Currency == StorageCurrency;
            internal int Total => (int)Math.Min(int.MaxValue, (long)TransportFee + StorageFee);
            internal string Carried;
            internal bool Sails => Carried == null;
        }

        internal static Quote QuoteFor(StoredShip record, ShipyardInfo orderedAt, ShipyardInfo to, int currency)
        {
            var from = Shipyards.ByName(record.shipyard) ?? orderedAt;
            var quote = new Quote { From = from, To = to, OrderedAt = orderedAt, Currency = currency, StorageCurrency = from == orderedAt ? currency : from.Currency };
            quote.Miles = Math.Max(0, ShipwrightAndTransport.Miles.BetweenShipyards(from.Name, to.Name));
            quote.Knots = Fees.TransportKnots(record.lengthM, record.massLb, record.cargoLb);
            quote.Book = GameClock.Hours;
            quote.Depart = quote.Book + FindingSailorsHours;
            quote.Arrive = quote.Depart + Fees.SeaHours(quote.Miles, quote.Knots);
            float perMetre = quote.FromOtherYard ? Fees.OtherYardPerMetre : Fees.NormalPerMetre;
            quote.TransportFee = Fees.TransportFee(record.lengthM, quote.Miles, record.cargoUnits, Money.Rate(currency) * Storage.FeeFactor(orderedAt), perMetre);
            quote.StorageFee = Fees.StorageDue(Fees.StorageDays(GameClock.Day + 1, record.dayStored), Storage.DailyFee(record, quote.StorageCurrency));
            quote.Carried = quote.FromOtherYard ? OtherYard : from.Wharf || to.Wharf ? AtWharf
                : Sailing.Voyages.WhyCarried(record) ?? Sailing.Voyages.WhyNoServiceBerth(from.Name);
            return quote;
        }

        internal const string OtherYard = "Booked at another shipyard.";
        internal const string AtWharf = "A trade office's wharf: on paper.";

        internal const string CarriedInstead = "No clear way out: the\nship is carried instead.";

        internal static bool Book(StoredShip record, Quote quote, Shipyard yard)
        {
            if (RecordOf(record.saveIndex) != null) return false;
            string bound = Storage.BoundToFleet(record);
            if (bound != null) { Notify.Show(bound); return false; }
            Sailing.VoyageJob job = null;
            string why = null;
            if (quote.Sails)
            {
                string refusal = Sailing.Voyages.ReleaseRefusal(quote.From) ?? Sailing.Voyages.BerthRefusal(record, quote.From);
                if (refusal != null) { Notify.Show(refusal); return false; }
                job = Sailing.Voyages.PlanJob(record, quote, yard, out why);
            }
            if (!PayBoth(quote)) return false;
            if (quote.Sails && job == null)
            {
                Log.Info("Sailing: " + Ships.NameOf(record.saveIndex) + " is carried instead: " + why);
                Notify.Show(CarriedInstead);
            }
            var transport = new TransportRecord
            {
                saveIndex = record.saveIndex, from = quote.From.Name, to = quote.To.Name, orderedAt = quote.OrderedAt.Name,
                bookedHour = quote.Book, departHour = quote.Depart, arriveHour = quote.Arrive,
                mode = job != null ? 1 : 0, lengthM = record.lengthM, feeUnits = record.feeUnits, job = job?.ToRecord(),
            };
            State.Save.transports.Add(transport);
            if (job != null) Plugin.Instance.StartCoroutine(Sailing.Voyages.Board(transport, record, yard));
            Log.Info("Booked " + Ships.NameOf(record.saveIndex) + " from " + quote.From.Name + " to " + quote.To.Name +
                (quote.FromOtherYard ? " at " + quote.OrderedAt.Name : "") + (job != null ? ", sailing" : ", on paper") +
                ": leaves on day " + GameClock.DayOf(quote.Depart) + ", arrives on day " + GameClock.DayOf(quote.Arrive) + ".");
            return true;
        }

        private static bool PayBoth(Quote quote)
        {
            if (quote.OneCurrency) return Money.Pay(quote.Currency, quote.Total);
            var coins = PlayerGold.currency;
            if (coins == null || coins[quote.Currency] < quote.TransportFee || coins[quote.StorageCurrency] < quote.StorageFee)
            {
                Notify.Show("Not enough money.");
                return false;
            }
            return Money.Pay(quote.Currency, quote.TransportFee) && Money.Pay(quote.StorageCurrency, quote.StorageFee);
        }

        private static float nextCheck;

        internal static void Tick(bool now = false)
        {
            if (State.Off || (!now && Time.time < nextCheck)) return;
            nextCheck = Time.time + 2f;
            if (!Sun.sun) return;
            if (State.Save.transports.Count == 0) return;
            double hours = GameClock.Hours;
            foreach (var transport in State.Save.transports.ToArray())
            {
                if (transport.tow)
                {
                    if (!Tow.PickedUp(transport))
                    {
                        if (!now) Tow.Check(transport, hours);
                        continue;
                    }
                    Tow.TellCrates(transport, hours, false);
                }
                if (transport.mode == 1 || hours < transport.arriveHour) continue;
                State.Save.transports.Remove(transport);
                var record = Storage.RecordOf(transport.saveIndex);
                if (record == null)
                {
                    if (!transport.tow) Log.Info(Ships.NameOf(transport.saveIndex) + "'s booking to " + transport.to + " ended; it wasn't stored, so it stays where it is.");
                    continue;
                }
                record.shipyard = transport.to;
                record.dayStored = GameClock.DayOf(transport.arriveHour);
                string name = Ships.NameOf(transport.saveIndex);
                Log.Info(name + " arrived in " + transport.to + ".");
                if (transport.tow) Tow.TellCrates(transport, hours, true);
                Notify.Later(Arrived(name, transport.to));
            }
        }

        internal static string Arrived(string name, string shipyard) => name + " arrived in\n" + shipyard + " shipyard.";
    }

    internal static class Tow
    {
        internal const float Knots = 8f;
        internal const double WaitHours = 24.0;
        internal const float BufferMetres = 150f;

        internal const string Booked = "It is booked for a tow.";
        internal const string Sank = "A sunk ship can't be towed.";
        internal const string InSight = "Ship is too close to tow,\nstore it in shipyard first";
        internal const string CratesTaken = "The tug crew has taken\nthe items in your crates\nfor themselves";

        internal static string Reached(string name) => "The tug reached\n" + name + ".";
        internal static string Cancelled(string name) => "The tug found no\n" + name + ": the towing\nfee is paid back.";
        internal static string CouldNotTake(string name) => "The tug couldn't take\n" + name + ": the towing\nfee is paid back.";
        internal static string RefusedAtPickup(string refusal) => "Store ship refuses it since its booking (\"" + refusal.Replace('\n', ' ') + "\")";

        internal static bool PickedUp(TransportRecord tow) => tow.pickupHour >= 0;

        internal struct Clock { internal double Book, Depart, Reach, PickupDue, Arrive; }

        internal static Clock Plan(double book, int tugMiles, int towMiles, float towKnots)
        {
            var clock = new Clock { Book = book, Depart = book + WaitHours };
            clock.Reach = clock.Depart + Fees.SeaHours(tugMiles, Knots);
            clock.PickupDue = clock.Reach + WaitHours;
            clock.Arrive = clock.PickupDue + Fees.SeaHours(towMiles, towKnots);
            return clock;
        }

        internal static float TowKnots(float massLb, float cargoLb) => Knots * Fees.LoadFactor(massLb, cargoLb);

        internal static bool Beyond(double atX, double atZ, double x, double z)
        {
            double dx = x - atX, dz = z - atZ;
            return dx * dx + dz * dz > (double)BufferMetres * BufferMetres;
        }

        internal static double TugProgress(double hours, double depart, double reach, double pickup, double arrive)
        {
            if (pickup < 0) return hours <= depart ? 0 : hours >= reach || reach <= depart ? 1 : (hours - depart) / (reach - depart);
            return 1 + (hours >= arrive || arrive <= pickup ? 1 : hours <= pickup ? 0 : (hours - pickup) / (arrive - pickup));
        }

        internal static Vector3 Real(Vector3 position) => position - Parking.Offset;

        internal static int MilesFrom(string shipyard, Vector3 position)
        {
            var port = Ports.ByName(shipyard);
            if (!port) return 0;
            Vector3 d = port.transform.position - position;
            d.y = 0f;
            return Miles.Round(d.magnitude, Miles.Timescale);
        }

        internal static string Refusal(PurchasableBoat boat)
        {
            if (Transport.RecordOf(Ships.IndexOf(boat)) != null) return Booked;
            var damage = boat.GetComponent<BoatDamage>();
            if (damage && damage.sunk) return Sank;
            if (TooNear(boat)) return InSight;
            return Storage.RefusalToStore(boat, true);
        }

        internal sealed class Quote
        {
            internal ShipyardInfo OrderedAt, To;
            internal Vector3 At;
            internal int Currency, TugMiles, TowMiles, TugFee, TowFee, CargoUnits;
            internal float LengthM, MassLb, CargoLb, TowKnots;
            internal Clock Hours;
            internal int Total => (int)Math.Min(int.MaxValue, (long)TugFee + TowFee);
        }

        internal static Quote QuoteFor(PurchasableBoat boat, ShipyardInfo orderedAt, ShipyardInfo to, int currency)
        {
            int index = Ships.IndexOf(boat);
            var quote = new Quote { OrderedAt = orderedAt, To = to, Currency = currency, At = Real(boat.transform.position) };
            quote.LengthM = Storage.LengthOf(boat, Ships.Describe(index, boat).Hull);
            var items = boat.GetComponent<BoatLocalItems>();
            quote.CargoUnits = Storage.CargoAboard(index, items);
            quote.MassLb = Weights.ShipMass(boat);
            quote.CargoLb = Weights.CargoPounds(index, items);
            quote.TowKnots = TowKnots(quote.MassLb, quote.CargoLb);
            quote.TugMiles = MilesFrom(orderedAt.Name, boat.transform.position);
            quote.TowMiles = MilesFrom(to.Name, boat.transform.position);
            quote.Hours = Plan(GameClock.Hours, quote.TugMiles, quote.TowMiles, quote.TowKnots);
            float rate = Money.Rate(currency) * Storage.FeeFactor(orderedAt);
            quote.TugFee = Fees.TugFee(quote.LengthM, quote.TugMiles, rate);
            quote.TowFee = Fees.TransportFee(quote.LengthM, quote.TowMiles, quote.CargoUnits, rate, Fees.TowPerMetre);
            return quote;
        }

        internal static bool Book(PurchasableBoat boat, Quote quote)
        {
            int index = Ships.IndexOf(boat);
            if (index <= 0 || Storage.RecordOf(index) != null) return false;
            string refusal = Refusal(boat);
            if (refusal != null) { Notify.Show(refusal); return false; }
            if (!Money.Pay(quote.Currency, quote.Total)) return false;
            var clock = quote.Hours;
            State.Save.transports.Add(new TransportRecord
            {
                saveIndex = index, from = quote.OrderedAt.Name, to = quote.To.Name, orderedAt = quote.OrderedAt.Name, tow = true,
                currency = quote.Currency, tugMiles = quote.TugMiles, towMiles = quote.TowMiles, tugFee = quote.TugFee, towFee = quote.TowFee,
                cargoUnits = quote.CargoUnits, lengthM = quote.LengthM, atX = quote.At.x, atZ = quote.At.z,
                massLb = quote.MassLb, cargoLb = quote.CargoLb,
                bookedHour = clock.Book, departHour = clock.Depart, reachHour = clock.Reach, arriveHour = clock.Arrive,
            });
            Log.Info("Booked a tow of " + Ships.NameOf(index) + " from " + quote.OrderedAt.Name + " to " + quote.To.Name + ": the tug's " + quote.TugMiles +
                " miles " + quote.TugFee + ", the tow's " + quote.TowMiles + " miles " + quote.TowFee + " (cargo worth " + quote.CargoUnits + " units; " +
                Weights.Text(quote.MassLb, quote.CargoLb) + ", towed at " + quote.TowKnots.ToString("0.0", CultureInfo.InvariantCulture) + " knots), " +
                Money.Short[quote.Currency] + "; it lies at (" + quote.At.x.ToString("F0", CultureInfo.InvariantCulture) + ", " +
                quote.At.z.ToString("F0", CultureInfo.InvariantCulture) + "). The tug leaves on day " + GameClock.DayOf(clock.Depart) + ", reaches it on day " +
                GameClock.DayOf(clock.Reach) + "; it arrives on day " + GameClock.DayOf(clock.Arrive) + " at the earliest.");
            return true;
        }

        private static readonly Dictionary<int, int> farChecks = new Dictionary<int, int>();
        private static readonly HashSet<int> fullLogged = new HashSet<int>();

        internal static void Check(TransportRecord tow, double hours)
        {
            if (GameState.justStarted || GameState.recovering) return;
            var boat = Ships.BoatOf(tow.saveIndex);
            string lost = Lost(tow, boat);
            if (lost != null) { Cancel(tow, lost); return; }
            if (!tow.reachedTold && hours >= tow.reachHour)
            {
                tow.reachedTold = true;
                string name = Ships.NameOf(tow.saveIndex);
                Log.Info("The tug reached " + name + ".");
                Notify.Later(Reached(name));
            }
            double due = tow.reachHour + WaitHours;
            if (hours < due) return;
            if (!OutOfSight(boat)) { tow.nearHour = hours; return; }
            if (Parking.FreeSlot(State.Save.stored) < 0)
            {
                if (fullLogged.Add(tow.saveIndex)) Log.Warn("The tug waits at " + Ships.NameOf(tow.saveIndex) + ": the storage field is full.");
                return;
            }
            string refused = Storage.PledgedOrAttached(boat, tow.saveIndex);
            if (refused != null) { Cancel(tow, RefusedAtPickup(refused), true); return; }
            PickUp(tow, boat, Math.Max(due, tow.nearHour));
        }

        private static string Lost(TransportRecord tow, PurchasableBoat boat)
        {
            if (!boat) return "it is no longer in the game";
            var saveable = boat.GetComponent<SaveableObject>();
            if (!saveable || !saveable.extraSetting || Compat.EconomyOverhaul.IsRented(tow.saveIndex)) return "it is no longer the player's";
            var damage = boat.GetComponent<BoatDamage>();
            if (damage && damage.sunk) return "it sank";
            if (GameState.waitingForShift || FloatingOriginManager.ShiftingThisFrame) return null;
            Vector3 at = Real(boat.transform.position);
            if (!Beyond(tow.atX, tow.atZ, at.x, at.z)) { farChecks.Remove(tow.saveIndex); return null; }
            farChecks.TryGetValue(tow.saveIndex, out int count);
            farChecks[tow.saveIndex] = ++count;
            if (count < 2) return null;
            float metres = new Vector2(at.x - tow.atX, at.z - tow.atZ).magnitude;
            return "it lies " + Mathf.RoundToInt(metres) + " m from its place at booking";
        }

        private static void Cancel(TransportRecord tow, string why, bool found = false)
        {
            State.Save.transports.Remove(tow);
            farChecks.Remove(tow.saveIndex);
            fullLogged.Remove(tow.saveIndex);
            Money.Refund(tow.currency, tow.towFee);
            string name = Ships.NameOf(tow.saveIndex);
            Log.Info("The tow of " + name + " to " + tow.to + " is cancelled: " + why + ". The tow leg's " + tow.towFee + " " + Money.Short[tow.currency] +
                " are paid back; the tug leg's " + tow.tugFee + " are kept.");
            Notify.Later(found ? CouldNotTake(name) : Cancelled(name));
        }

        internal const float PickupDistanceCap = 3000f;

        internal static bool OutOfSight(PurchasableBoat boat)
        {
            var horizon = boat.GetComponentInChildren<BoatHorizon>(true);
            var root = horizon ? horizon.transform.parent : null;
            if (root && !root.gameObject.activeSelf) return true;
            var player = Refs.observerMirror;
            return horizon && player && Vector3.Distance(horizon.transform.position, player.transform.position) >= PickupDistance(horizon.fullySunkDistance);
        }

        internal static float PickupDistance(float fullySunkDistance) => Math.Min(fullySunkDistance, PickupDistanceCap);

        internal const float BookingDistance = 1500f;

        internal static bool TooNear(PurchasableBoat boat)
        {
            var player = Refs.observerMirror;
            return player && Vector3.Distance(boat.transform.position, player.transform.position) < BookingDistance;
        }

        private static void PickUp(TransportRecord tow, PurchasableBoat boat, double pickupHour)
        {
            int index = tow.saveIndex;
            int slot = Parking.FreeSlot(State.Save.stored);
            if (!boat.gameObject.activeSelf) boat.gameObject.SetActive(true);
            var items = boat.GetComponent<BoatLocalItems>();
            tow.cratesTaken = TakeCrateContents(index, items);
            GameAccess.PackCargo(items, out _);
            Storage.LogCrates("tug pickup", index, items);
            Storage.ForgetBoat(boat.transform);
            tow.pickupHour = pickupHour;
            tow.arriveHour = pickupHour + Fees.SeaHours(tow.towMiles, TowKnots(tow.massLb, tow.cargoLb));
            State.Save.stored.Add(new StoredShip
            {
                saveIndex = index, shipyard = tow.to, slot = slot, dayStored = GameClock.DayOf(tow.arriveHour),
                lengthM = tow.lengthM, feeUnits = Fees.DailyUnits(boat.price), cargoUnits = tow.cargoUnits,
                massLb = tow.massLb, cargoLb = tow.cargoLb,
            });
            farChecks.Remove(index);
            fullLogged.Remove(index);
            Log.Info("The tug took " + Ships.NameOf(index) + " (save index " + index + ") on hour " + pickupHour.ToString("F1", CultureInfo.InvariantCulture) +
                " to slot " + slot + (tow.cratesTaken > 0 ? ", " + tow.cratesTaken + " item(s) in crates taken" : "") + "; it arrives in " + tow.to +
                " on day " + GameClock.DayOf(tow.arriveHour) + ".");
            Plugin.Instance.StartCoroutine(Teleporter.Move(boat, Parking.World(State.Save.parkingField, slot), Parking.Heading, false));
        }

        private static int TakeCrateContents(int index, BoatLocalItems items)
        {
            var crates = Storage.FilledCrates(index, items);
            if (crates.Count == 0) return 0;
            var prefabs = SaveLoadManager.instance ? SaveLoadManager.instance.GetCurrentPrefabs() : null;
            var byId = new Dictionary<int, SaveablePrefab>();
            var doomed = new List<SaveablePrefab>();
            if (prefabs != null)
                foreach (var prefab in prefabs)
                {
                    if (!prefab) continue;
                    byId[prefab.instanceId] = prefab;
                    if (CrateRule.InCrate(new CrateRule.Item(prefab.instanceId, 0, prefab.currentCrateId), crates)) doomed.Add(prefab);
                }
            int count = 0;
            foreach (var prefab in doomed)
            {
                var item = prefab ? prefab.GetComponent<ShipItem>() : null;
                if (!item) continue;
                var inventory = byId.TryGetValue(prefab.currentCrateId, out var crate) && crate ? crate.GetComponent<CrateInventory>() : null;
                if (inventory) inventory.WithdrawItem(item);
                item.DestroyItem();
                count++;
            }
            var cached = items ? items.GetCachedItems() : null;
            if (cached != null) count += cached.RemoveAll(d => d != null && CrateRule.InCrate(new CrateRule.Item(d.instanceId, 0, d.crateId), crates));
            return count;
        }

        internal static void TellCrates(TransportRecord tow, double hours, bool arriving)
        {
            if (tow.cratesTaken <= 0 || tow.cratesTold || (!arriving && hours < tow.pickupHour + WaitHours)) return;
            tow.cratesTold = true;
            Notify.Later(CratesTaken);
        }
    }

    internal static class Weights
    {
        private static readonly FieldInfo SelfMass = AccessTools.Field(typeof(BoatMass), "selfMass");
        private static readonly FieldInfo PartsMass = AccessTools.Field(typeof(BoatMass), "partsMass");
        private static readonly MethodInfo SailMass = AccessTools.Method(typeof(BoatMass), "GetSailMass", new[] { typeof(Sail) });

        internal static float ShipMass(PurchasableBoat boat)
        {
            var body = boat ? boat.GetComponent<Rigidbody>() : null;
            var mass = boat ? boat.GetComponent<BoatMass>() : null;
            if (!mass || SelfMass == null) return body ? body.mass : 0f;
            try
            {
                float sum = (float)SelfMass.GetValue(mass) + (PartsMass != null ? (float)PartsMass.GetValue(mass) : 0f);
                var parts = boat.GetComponent<BoatCustomParts>();
                if (parts && parts.availableParts != null)
                    foreach (var part in parts.availableParts)
                    {
                        var option = part != null ? part.GetActiveOption() : null;
                        if (!option) continue;
                        sum += option.mass;
                        var mast = option.GetComponent<Mast>();
                        if (!mast || mast.sails == null || SailMass == null) continue;
                        foreach (var sail in mast.sails)
                        {
                            var s = sail ? sail.GetComponent<Sail>() : null;
                            if (s) sum += (float)SailMass.Invoke(mass, new object[] { s });
                        }
                    }
                return sum;
            }
            catch (Exception e)
            {
                Log.Warn("Reading " + boat.name + "'s mass failed: " + e.Message);
                return body ? body.mass : 0f;
            }
        }

        internal static float CargoPounds(int index, BoatLocalItems cache)
        {
            double sum = 0;
            foreach (var prefab in Storage.Aboard(index))
            {
                var item = prefab.GetComponent<ShipItem>();
                if (!item) continue;
                var soup = item.GetComponent<ShipItemSoup>();
                sum += ItemPounds(item, item.amount, item.health, soup ? SoupPounds(soup.currentWater, soup.currentEnergy, soup.currentUncookedEnergy) : 0f);
            }
            var cached = cache ? cache.GetCachedItems() : null;
            if (cached != null)
                foreach (var data in cached)
                {
                    var prefab = data != null ? Storage.PrefabOf(data.prefabIndex) : null;
                    var item = prefab ? prefab.GetComponent<ShipItem>() : null;
                    if (item) sum += ItemPounds(item, data.itemAmount, data.itemHealth,
                        item.GetComponent<ShipItemSoup>() ? SoupPounds(data.itemHealth, data.itemAmount, data.extraValue0) : 0f);
                }
            return (float)sum;
        }

        internal static float SoupPounds(float water, float energy, float uncooked) => water + energy / 20f + uncooked / 20f;

        private static float ItemPounds(ShipItem item, float amount, float health, float soup)
        {
            float pounds = item.mass;
            var crate = item as ShipItemCrate;
            var goods = crate ? crate.GetContainedPrefab() : null;
            var goodsItem = goods ? goods.GetComponent<ShipItem>() : null;
            if (goodsItem) pounds += goodsItem.mass * amount;
            if (item.GetComponent<ShipItemBottle>()) pounds += health;
            if (item.GetComponent<ShipItemTea>() || item.GetComponent<ShipItemSalt>()) pounds += amount * 0.1f;
            return Math.Max(0f, pounds + soup);
        }

        internal static string Text(float massLb, float cargoLb) =>
            "ship " + Mathf.RoundToInt(massLb) + " lb, cargo " + Mathf.RoundToInt(cargoLb) + " lb";
    }

    internal static class Miles
    {
        internal const float DefaultTimescale = 0.008f;

        internal static float MetresPerMile(float initialTimescale) =>
            0.514444f / (initialTimescale > 0f ? initialTimescale : DefaultTimescale);

        internal static int Round(float metres, float initialTimescale)
        {
            float distance = metres / 100f;
            return Fees.Round(distance * 100f / MetresPerMile(initialTimescale));
        }

        internal static float Exact(float metres, float initialTimescale) => metres / MetresPerMile(initialTimescale);

        internal static string Text(float miles)
        {
            int rounded = Fees.Round(miles);
            return rounded + (rounded == 1 ? " mile" : " miles");
        }

        private struct Route
        {
            internal string A, B; internal int Miles;
            internal Route(string a, string b, int miles) { A = a; B = b; Miles = miles; }
        }

        private static readonly Route[] Table =
        {
            new Route("Dragon Cliffs", "Kicia Bay", 523),
            new Route("Gold Rock City", "Kicia Bay", 1162),
            new Route("Gold Rock City", "Dragon Cliffs", 1347),
            new Route("Fort Aestrin", "Dragon Cliffs", 1385),
            new Route("Gold Rock City", "Fort Aestrin", 1503),
            new Route("Fort Aestrin", "Kicia Bay", 1740),
            new Route("Dragon Cliffs", "Chronos", 2660),
            new Route("Fort Aestrin", "Chronos", 3062),
            new Route("Kicia Bay", "Chronos", 3089),
            new Route("Gold Rock City", "Chronos", 3951),
            new Route("Firefly Grotto", "Fort Aestrin", 36),
            new Route("Serpent Isle", "Dragon Cliffs", 81),
            new Route("Oasis", "Gold Rock City", 232),
            new Route("Serpent Isle", "Kicia Bay", 556),
            new Route("Oasis", "Kicia Bay", 1290),
            new Route("Serpent Isle", "Gold Rock City", 1298),
            new Route("Serpent Isle", "Fort Aestrin", 1307),
            new Route("Serpent Isle", "Firefly Grotto", 1325),
            new Route("Oasis", "Fort Aestrin", 1329),
            new Route("Oasis", "Serpent Isle", 1333),
            new Route("Oasis", "Firefly Grotto", 1366),
            new Route("Oasis", "Dragon Cliffs", 1392),
            new Route("Firefly Grotto", "Dragon Cliffs", 1402),
            new Route("Firefly Grotto", "Gold Rock City", 1539),
            new Route("Firefly Grotto", "Kicia Bay", 1764),
            new Route("Serpent Isle", "Chronos", 2687),
            new Route("Firefly Grotto", "Chronos", 3042),
            new Route("Oasis", "Chronos", 3929),
        };

        internal static int FromTable(string a, string b)
        {
            foreach (var route in Table)
                if ((route.A == a && route.B == b) || (route.A == b && route.B == a)) return route.Miles;
            return -1;
        }

        internal static float Timescale => Sun.sun ? Sun.sun.initialTimescale : DefaultTimescale;

        internal static float Flat(Vector3 a, Vector3 b)
        {
            float x = a.x - b.x, z = a.z - b.z;
            return Mathf.Sqrt(x * x + z * z);
        }

        internal static float ExactBetween(Vector3 a, Vector3 b) => Exact(Flat(a, b), Timescale);

        internal static int BetweenShipyards(string a, string b)
        {
            var portA = Ports.ByName(a); var portB = Ports.ByName(b);
            return portA && portB ? Round(Flat(portA.transform.position, portB.transform.position), Timescale) : FromTable(a, b);
        }
    }

    internal sealed partial class Board
    {
        private void TripPage(TransportRecord transport, bool arriving)
        {
            page.Block(BoardPage.Left, 0.64f, "Origin port:", transport.from);
            page.Block(BoardPage.Left, 0.41f, "Destination:", transport.to);
            bool heldUp = Transport.HeldUp(transport);
            if (arriving)
                page.Block(BoardPage.Left, 0.18f, "Arrives:", heldUp ? Whereabouts.HeldUp : "day " + GameClock.DayOf(Transport.ExpectedArrival(transport)),
                    Fees.AtSea(transport.arriveHour - transport.departHour));
            else
                page.Block(BoardPage.Left, 0.18f, "Leaves:", heldUp ? Whereabouts.HeldUp : "day " + GameClock.DayOf(transport.departHour));
        }

        private void ShowDestinations(int index, string to, bool confirm)
        {
            var record = Storage.RecordOf(index);
            if (record == null || Transport.RecordOf(index) != null) { ShowShips(index); return; }
            string bound = Storage.BoundToFleet(record);
            if (bound != null) { Notify.Show(bound); ShowShips(index); return; }
            var from = Shipyards.ByName(record.shipyard) ?? info;
            var destinations = new List<KeyValuePair<ShipyardInfo, int>>();
            foreach (var other in Shipyards.Table)
                if (other != from && Shipyards.Present(other))
                    destinations.Add(new KeyValuePair<ShipyardInfo, int>(other, Miles.BetweenShipyards(from.Name, other.Name)));
            destinations.Sort((a, b) => a.Value.CompareTo(b.Value));
            items.Clear();
            int selected = 0;
            for (int i = 0; i < destinations.Count; i++)
            {
                string name = destinations[i].Key.Name;
                items.Add(new BoardItem { Text = "to " + name, Clicked = () => ShowDestinations(index, name, false) });
                if (name == to) selected = i;
            }
            ShowList(BoardList.Destinations, destinations.Count > 0 ? selected : -1, false, "back", () => ShowShips(index));
            if (destinations.Count == 0) { BeginPage(() => ShowShips(index)); page.Title("No other shipyard", false); return; }
            TransportPage(index, record, destinations[selected].Key, confirm);
        }

        private void TransportPage(int index, StoredShip record, ShipyardInfo destination, bool confirm)
        {
            var quote = Transport.QuoteFor(record, info, destination, yard.region);
            BeginPage(() => ShowDestinations(index, destination.Name, confirm));
            page.Title(Ships.NameOf(index) + " to " + destination.Name, false);
            page.Block(BoardPage.Left, 0.70f, "Origin port:", quote.From.Name);
            page.Block(BoardPage.Left, 0.50f, "Destination:", destination.Name);
            page.Block(BoardPage.Left, 0.30f, "Leaves:", "day " + GameClock.DayOf(quote.Depart), "a day to find sailors");
            page.Block(BoardPage.Left, 0.04f, "Arrives:", "day " + GameClock.DayOf(quote.Arrive), Fees.AtSea(quote.Arrive - quote.Depart));
            page.Line(0, "Distance: " + quote.Miles + " miles");
            page.Line(1, (quote.Sails ? "Sails at " : "Carried at ") + quote.Knots.ToString("0.0", CultureInfo.InvariantCulture) + " knots");
            string storage = Money.Amount(quote.StorageFee) + (quote.OneCurrency ? "" : " " + Money.Short[quote.StorageCurrency]);
            string ask = quote.OneCurrency ? "Pay " + Money.Amount(quote.Total) + " and send?" : "Pay " + Money.Amount(quote.TransportFee) + " + " + storage + "?";
            var warning = page.Line(2, confirm ? ask : "Cannot be cancelled.");
            page.Fee("Fee:", Money.Amount(quote.OneCurrency ? quote.Total : quote.TransportFee), Money.Names[quote.Currency]);
            page.RouteMap(Ports.ByName(quote.From.Name), Ports.ByName(destination.Name));
            BoardButton main = null;
            main = page.MainButton(confirm ? "Confirm" : "Send", () =>
            {
                if (!confirm)
                {
                    confirm = true;
                    if (warning) warning.text = ask;
                    BoardPage.Relabel(main, "Confirm");
                    return;
                }
                var fresh = Transport.QuoteFor(record, info, destination, yard.region);
                if (fresh.TransportFee != quote.TransportFee || fresh.StorageFee != quote.StorageFee || GameClock.DayOf(fresh.Arrive) != GameClock.DayOf(quote.Arrive))
                {
                    Notify.Show("The fee has changed.");
                    TransportPage(index, record, destination, true);
                    return;
                }
                if (Transport.Book(record, fresh, yard)) ShowShips(index);
            });
        }

        private void ShowTowDestinations(int index, string to, bool confirm)
        {
            var boat = Ships.BoatOf(index);
            if (!boat || Storage.RecordOf(index) != null || Transport.RecordOf(index) != null) { ShowShips(index); return; }
            string refusal = Tow.Refusal(boat);
            if (refusal != null) { Notify.Show(refusal); ShowShips(index); return; }
            var destinations = new List<KeyValuePair<ShipyardInfo, int>>();
            foreach (var other in Shipyards.Table)
                if (Shipyards.Present(other))
                    destinations.Add(new KeyValuePair<ShipyardInfo, int>(other, Tow.MilesFrom(other.Name, boat.transform.position)));
            destinations.Sort((a, b) => a.Value.CompareTo(b.Value));
            items.Clear();
            int selected = 0;
            for (int i = 0; i < destinations.Count; i++)
            {
                string name = destinations[i].Key.Name;
                items.Add(new BoardItem { Text = "to " + name, Clicked = () => ShowTowDestinations(index, name, false) });
                if (name == to) selected = i;
            }
            ShowList(BoardList.Destinations, destinations.Count > 0 ? selected : -1, false, "back", () => ShowShips(index));
            if (destinations.Count == 0) { BeginPage(() => ShowShips(index)); page.Title("No shipyard", false); return; }
            TowPage(index, boat, destinations[selected].Key, confirm);
        }

        private void TowPage(int index, PurchasableBoat boat, ShipyardInfo destination, bool confirm)
        {
            var quote = Tow.QuoteFor(boat, info, destination, yard.region);
            var clock = quote.Hours;
            BeginPage(() => ShowTowDestinations(index, destination.Name, confirm));
            page.Title(Ships.NameOf(index) + " to " + destination.Name, false);
            page.Block(BoardPage.Left, 0.70f, "Tugboat leave:", "day " + GameClock.DayOf(clock.Depart));
            page.Block(BoardPage.Left, 0.50f, "Reach ship in:", "day " + GameClock.DayOf(clock.Reach));
            page.Block(BoardPage.Left, 0.30f, "Arrives:", "day " + GameClock.DayOf(clock.Arrive), "at the earliest");
            var toShip = page.Line(0, "To ship: " + Miles.Text(quote.TugMiles));
            var back = page.Line(1, "Back to port: " + Miles.Text(quote.TowMiles));
            BoardPage.FitLines(toShip, back);
            string ask = "Pay " + Money.Amount(quote.Total) + " and send?";
            var warning = page.Line(2, confirm ? ask : "Cannot be cancelled.");
            page.Fee("Fee:", Money.Amount(quote.Total), Money.Names[quote.Currency]);
            page.TowMap(Ports.ByName(info.Name), quote.At, Ports.ByName(destination.Name), -1, null, 0f);
            BoardButton main = null;
            main = page.MainButton(confirm ? "Confirm" : "Send", () =>
            {
                if (!confirm)
                {
                    confirm = true;
                    if (warning) warning.text = ask;
                    BoardPage.Relabel(main, "Confirm");
                    return;
                }
                var fresh = boat ? Tow.QuoteFor(boat, info, destination, yard.region) : null;
                if (fresh == null) { ShowShips(index); return; }
                if (fresh.TugFee != quote.TugFee || fresh.TowFee != quote.TowFee || GameClock.DayOf(fresh.Hours.Arrive) != GameClock.DayOf(clock.Arrive))
                {
                    Notify.Show("The fee has changed.");
                    TowPage(index, boat, destination, true);
                    return;
                }
                if (Tow.Book(boat, fresh)) ShowShips(index);
            });
        }

        private void TowTripPage(TransportRecord tow)
        {
            double hours = GameClock.Hours, due = tow.reachHour + Tow.WaitHours;
            page.Block(BoardPage.Left, 0.64f, "Tug from:", tow.from);
            page.Block(BoardPage.Left, 0.41f, "Destination:", tow.to);
            if (Tow.PickedUp(tow))
                page.Block(BoardPage.Left, 0.18f, "Arrives:", "day " + GameClock.DayOf(tow.arriveHour), "under tow");
            else if (hours < tow.departHour)
                page.Block(BoardPage.Left, 0.18f, "Tug leaves:", "day " + GameClock.DayOf(tow.departHour), "reaches the ship day " + GameClock.DayOf(tow.reachHour));
            else if (hours < tow.reachHour)
                page.Block(BoardPage.Left, 0.18f, "Reaches the ship:", "day " + GameClock.DayOf(tow.reachHour), "on its way to the ship");
            else
                page.Block(BoardPage.Left, 0.18f, "Tug waiting:", "at your ship", hours < due ? "takes the ship day " + GameClock.DayOf(due) : "until nobody is near");
            double tug = Tow.TugProgress(hours, tow.departHour, tow.reachHour, tow.pickupHour, tow.arriveHour);
            page.TowMap(Ports.ByName(tow.from), new Vector3(tow.atX, 0f, tow.atZ), Ports.ByName(tow.to), tug, BoardPage.TripMapPlace, BoardPage.TripMapScale);
        }
    }

    internal sealed partial class BoardPage
    {
        internal static readonly Vector3 TripMapPlace = new Vector3(-0.42f, 0.2f, 0.65f);
        internal const float TripMapScale = 0.6f;

        internal void TowMap(Port yard, Vector3 her, Port destination, double tug, Vector3? place, float scale)
        {
            var fit = MapFit.FromPorts();
            if (fit == null || !parts.OceanMap || !yard || !destination) return;
            Vector3 a = fit.Marker(yard), b = fit.At(her), c = fit.Marker(destination);
            var map = MapCopy(parts.OceanMap);
            if (place.HasValue)
            {
                map.transform.localPosition = place.Value;
                map.transform.localScale = Vector3.one * scale;
            }
            var filter = map.GetComponent<MeshFilter>();
            var mesh = filter ? filter.sharedMesh : null;
            Vector2 min = mesh ? (Vector2)mesh.bounds.min : new Vector2(float.MinValue, float.MinValue);
            Vector2 max = mesh ? (Vector2)mesh.bounds.max : new Vector2(float.MaxValue, float.MaxValue);
            var line = map.GetComponentInChildren<LineRenderer>(true);
            if (line)
            {
                var pieces = MapClip.Inside(new[] { a, b, c }, min, max);
                line.positionCount = 0;
                for (int i = 0; i < pieces.Count; i++)
                {
                    var drawn = i == 0 ? line : LineLike(line, map);
                    drawn.positionCount = pieces[i].Count;
                    drawn.SetPositions(pieces[i].ToArray());
                }
            }
            var marker = map.transform.Find("Line destination");
            if (marker)
            {
                marker.localPosition = c;
                marker.gameObject.SetActive(MapClip.Contains(c, min, max));
                Vector3 at = tug <= 1 ? Vector3.Lerp(a, b, (float)tug) : Vector3.Lerp(b, c, (float)(tug - 1));
                if (tug >= 0 && MapClip.Contains(at, min, max))
                {
                    var copy = Object.Instantiate(marker.gameObject, map.transform, false);
                    copy.name = "shipwright tug";
                    copy.SetActive(true);
                    copy.transform.localScale = marker.localScale * 0.6f;
                    copy.transform.localPosition = at;
                }
            }
            map.SetActive(true);
        }

        private static LineRenderer LineLike(LineRenderer line, GameObject map)
        {
            if (line.gameObject != map) return Object.Instantiate(line.gameObject, line.transform.parent, false).GetComponent<LineRenderer>();
            var go = new GameObject("shipwright route piece") { layer = map.layer };
            go.transform.SetParent(map.transform, false);
            var copy = go.AddComponent<LineRenderer>();
            copy.sharedMaterials = line.sharedMaterials;
            copy.useWorldSpace = line.useWorldSpace;
            copy.widthCurve = line.widthCurve;
            copy.widthMultiplier = line.widthMultiplier;
            copy.colorGradient = line.colorGradient;
            copy.alignment = line.alignment;
            copy.textureMode = line.textureMode;
            copy.numCapVertices = line.numCapVertices;
            copy.numCornerVertices = line.numCornerVertices;
            copy.shadowCastingMode = line.shadowCastingMode;
            copy.receiveShadows = line.receiveShadows;
            copy.sortingLayerID = line.sortingLayerID;
            copy.sortingOrder = line.sortingOrder;
            return copy;
        }

        internal static void FitLines(params TextMesh[] lines)
        {
            if (lines.Length == 0 || !lines[0]) return;
            float allowed = TextFit.Width(lines[0], "Cannot be cancelled."), widest = 0f;
            foreach (var line in lines) if (line) widest = Math.Max(widest, TextFit.Width(line, line.text));
            if (allowed <= 0f || widest <= allowed) return;
            foreach (var line in lines) if (line) line.transform.localScale = LineScale * (allowed / widest);
        }
    }

    internal sealed class MapFit
    {
        internal readonly double[] X, Y;
        private const float MarkerZ = -0.0001f;

        internal MapFit(double[] x, double[] y) { X = x; Y = y; }

        internal static double[] Solve(IList<double> xs, IList<double> zs, IList<double> ms)
        {
            int n = xs.Count;
            if (n < 3 || zs.Count != n || ms.Count != n) return null;
            double mx = 0, mz = 0, mm = 0;
            for (int i = 0; i < n; i++) { mx += xs[i]; mz += zs[i]; mm += ms[i]; }
            mx /= n; mz /= n; mm /= n;
            double sxx = 0, sxz = 0, szz = 0, sxm = 0, szm = 0;
            for (int i = 0; i < n; i++)
            {
                double dx = xs[i] - mx, dz = zs[i] - mz, dm = ms[i] - mm;
                sxx += dx * dx; sxz += dx * dz; szz += dz * dz; sxm += dx * dm; szm += dz * dm;
            }
            double det = sxx * szz - sxz * sxz;
            if (det <= 1e-9 * sxx * szz || det <= 0) return null;
            double a = (sxm * szz - szm * sxz) / det, b = (szm * sxx - sxm * sxz) / det;
            return new[] { a, b, mm - a * mx - b * mz };
        }

        internal static MapFit FromPorts()
        {
            var xs = new List<double>(); var zs = new List<double>(); var mapX = new List<double>(); var mapY = new List<double>();
            foreach (var port in Ports.All())
            {
                if (!port.oceanMapLocation) continue;
                Vector3 real = Tow.Real(port.transform.position);
                Vector3 marker = port.oceanMapLocation.localPosition;
                xs.Add(real.x); zs.Add(real.z); mapX.Add(marker.x); mapY.Add(marker.y);
            }
            var x = Solve(xs, zs, mapX);
            var y = Solve(xs, zs, mapY);
            return x != null && y != null ? new MapFit(x, y) : null;
        }

        internal Vector3 At(Vector3 real) =>
            new Vector3((float)(X[0] * real.x + X[1] * real.z + X[2]), (float)(Y[0] * real.x + Y[1] * real.z + Y[2]), MarkerZ);

        internal Vector3 Marker(Port port) => port.oceanMapLocation ? port.oceanMapLocation.localPosition : At(Tow.Real(port.transform.position));
    }

    internal static class MapClip
    {
        internal static bool Contains(Vector3 p, Vector2 min, Vector2 max) => p.x >= min.x && p.x <= max.x && p.y >= min.y && p.y <= max.y;

        internal static List<List<Vector3>> Inside(IList<Vector3> points, Vector2 min, Vector2 max)
        {
            var pieces = new List<List<Vector3>>();
            List<Vector3> piece = null;
            for (int i = 0; i + 1 < points.Count; i++)
            {
                Vector3 p = points[i], q = points[i + 1];
                double t0 = 0, t1 = 1, dx = q.x - p.x, dy = q.y - p.y;
                bool seen = Edge(-dx, p.x - min.x, ref t0, ref t1) && Edge(dx, max.x - p.x, ref t0, ref t1)
                    && Edge(-dy, p.y - min.y, ref t0, ref t1) && Edge(dy, max.y - p.y, ref t0, ref t1) && t1 > t0;
                if (!seen) { piece = null; continue; }
                if (piece == null || t0 > 0)
                {
                    piece = new List<Vector3> { Vector3.Lerp(p, q, (float)t0) };
                    pieces.Add(piece);
                }
                piece.Add(Vector3.Lerp(p, q, (float)t1));
                if (t1 < 1) piece = null;
            }
            return pieces;
        }

        private static bool Edge(double num, double limit, ref double t0, ref double t1)
        {
            if (num == 0) return limit >= 0;
            double t = limit / num;
            if (num < 0) { if (t > t1) return false; if (t > t0) t0 = t; }
            else { if (t < t0) return false; if (t < t1) t1 = t; }
            return true;
        }
    }
}
