using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Model;
using UI;
using UI.Common;
using UnityEngine;

namespace QbanRambo.TrainOrders;

internal static class OrderActions
{
  private const int SpeedStep = 5;
  private static readonly int[] GoBackTimes = { 1, 2, 3, 4, 5, 10, 15, 20 };

  internal const int MaxCut = 10;

  private static readonly int[] WaitHourOptions = { 1, 2, 4, 6, 8, 10, 12 };

  private static readonly int[] WaitMinuteOptions = { 5, 10, 15, 30, 45 };

  internal static readonly int[] BelowOptions = { 25, 50, 75, Fuel.Always };

  private static List<OrderStep> _copied = new();
  private static bool _copiedRepeat;
  private static bool _copiedPassSignals;
  private static string _copiedFrom;

  internal static string Status(OrderList orders)
  {
    if (orders.Running && !orders.Finished) return $"Running, order {orders.Current + 1} of {orders.Steps.Count}";
    if (orders.Status != null) return orders.Status;
    return orders.Steps.Count == 0 ? "No orders" : "Stopped";
  }

  internal static string Describe(OrderStep step)
  {
    return step.Kind switch
    {
      StepKind.Move when step.Waypoint is { WantsCouple: true } waypoint => $"Couple to {CarName(waypoint.CoupleToCarId)}",
      StepKind.Move => $"Go to {Places.NameFor(step.Waypoint?.LocationString) ?? "waypoint"}",
      StepKind.Cut => DescribeCut(step),
      StepKind.WaitLoad => "Wait until loaded",
      StepKind.WaitUnload => "Wait until unloaded",
      StepKind.WaitDay => step.Count == 0 ? "Wait until tomorrow" : $"Wait until {Clock(step.WaitHour)}",
      StepKind.WaitMinutes => $"Wait {step.Count} minutes",
      StepKind.WaitTime => $"Wait until {ClockMinute(step.Count)}",
      StepKind.WaitRepair => "Wait until repaired",
      StepKind.WaitHours => $"Wait {Hours(step.Count)}",
      StepKind.Station => $"Go to {Passengers.Name(step.StationId)}",
      StepKind.Refuel => Fuel.Describe(step.FuelIds),
      StepKind.Turntable => DescribeTurntable(step),
      StepKind.PickUp => step.Count == Maneuvers.AllCars ? "Pick up all cars" : step.Count == 1 ? "Pick up 1 car" : $"Pick up {step.Count} cars",
      StepKind.CoupleBack => "Couple back to the cars it left",
      StepKind.CoupleTo => "Couple to the cars left by an earlier order",
      StepKind.RunAround => step.Side == CutSide.Rear ? "Run around the cars behind" : "Run around the cars in front",
      StepKind.SetSpeed => step.Count < 0 ? "Set speed to max" : $"Set speed {step.Count} mph",
      StepKind.GoBack => $"Go back to an earlier order{GoBackCondition(step)}",
      StepKind.Timetable => step.Count == OrderStep.TimetableNone ? "No timetable train" : step.Count == OrderStep.TimetableNext ? "Next timetable train" : $"Timetable train {TimetableTrains.Short(step.Symbol)}",
      StepKind.WaitSpotted => "Wait until no car is spotted",
      StepKind.WaitFull => step.Count >= 0 ? $"Wait until the coaches are full or {ClockMinute(step.Count)}" : "Wait until the coaches are full",
      StepKind.WaitCars => step.Count == 1 ? "Wait until the train has a car" : $"Wait until the train has {step.Count} cars",
      StepKind.RunJob => SavedJobs.Find(step.Job) != null ? $"Run the saved job \"{step.Job}\"" : $"Run the saved job \"{step.Job}\" (not saved any more)",
      _ => "Unknown order"
    };
  }

  internal static string RowText(OrderStep step, OrderList orders)
  {
    if (step.Kind == StepKind.CoupleTo)
    {
      var source = orders.IndexOfId(step.From);
      return source < 0 ? "Couple to cars left by a removed order" : $"Couple to the cars left by order {source + 1}";
    }
    if (step.Kind == StepKind.GoBack)
    {
      var target = orders.IndexOfId(step.From);
      var laps = step.Times.HasValue && step.Laps.HasValue ? $" ({step.Laps.Value} left)" : "";
      return target < 0 ? "Go back to a removed order" : $"Go back to order {target + 1}{GoBackCondition(step)}{laps}";
    }
    if (step.Kind != StepKind.Turntable) return Describe(step);
    var name = Turntables.Find(step.TurntableId)?.Name;
    return string.IsNullOrEmpty(name) ? "Turntable" : char.ToUpperInvariant(name[0]) + name.Substring(1);
  }

  private static string DescribeTurntable(OrderStep step)
  {
    var site = Turntables.Find(step.TurntableId);
    var name = site?.Name ?? "turntable";
    if (!step.Exit.HasValue) return $"Turn around at the {name}";
    var track = site?.Tracks.FirstOrDefault(candidate => candidate.Index == step.Exit.Value);
    if (track == null) return $"Use the {name}";
    return track.Stall ? $"Park on {track.Label} at the {name}" : $"Leave the {name} on {track.Label}";
  }

  internal static IReadOnlyList<MenuItem> SpeedItems(Car locomotive)
  {
    var limit = Track.TrackSegment.RailroadSpeedLimitMph;
    var items = new List<MenuItem>();
    for (var mph = SpeedStep; mph < limit; mph += SpeedStep)
    {
      var speed = mph;
      items.Add(MenuItem.Action($"{speed} mph", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.SetSpeed(speed)))), "This order and the trips after it"));
    }
    items.Add(MenuItem.Action($"Max ({limit} mph)", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.SetSpeed(OrderStep.MaxSpeed)))), "The railroad's speed limit, for this order and the trips after it"));
    return items;
  }

  internal static IReadOnlyList<MenuItem> TurntableItems(BaseLocomotive locomotive)
  {
    var sites = Turntables.Sites();
    if (sites.Count == 0) return new[] { MenuItem.Action("No turntables available", () => { }, null, true) };
    var origin = locomotive.GetCenterPosition(Track.Graph.Shared.Current);
    return sites
      .OrderBy(site => Vector3.Distance(origin, site.Turntable.Position))
      .Select(site =>
      {
        var id = site.Turntable.id;
        var distance = Vector3.Distance(origin, site.Turntable.Position);
        return MenuItem.Action(site.Name, () => Run(() => AddTurntable(locomotive, id, null)), $"{Fuel.Distance(distance)}, turn around (change it in the order)");
      })
      .ToList();
  }

  internal static void AddTurntable(Car locomotive, string turntableId, int? exit)
  {
    Edit(locomotive, orders => orders.Add(OrderStep.Turntable(turntableId, exit)));
  }

  internal static List<(int? Exit, string Label)> ExitOptions(TurntableSite site)
  {
    var options = new List<(int? Exit, string Label)> { (null, "Turn around") };
    if (site == null) return options;
    options.AddRange(site.Tracks.Where(track => track.Stall).Select(track => ((int?)track.Index, $"Park on {track.Label}")));
    options.AddRange(site.Tracks.Where(track => !track.Stall).Select(track => ((int?)track.Index, $"Leave on {track.Label}")));
    return options;
  }

  internal static List<(string Track, string Label)> TrackOptions(string stationId)
  {
    var options = new List<(string Track, string Label)> { (null, "Shortest route") };
    options.AddRange(StationTracks.Options(Passengers.Stop(stationId)));
    return options;
  }

  internal static void SetTrack(Car locomotive, int index, string track)
  {
    Edit(locomotive, orders =>
    {
      if (index >= 0 && index < orders.Steps.Count) orders.Steps[index] = orders.Steps[index].WithTrack(track);
    });
  }

  internal static List<(bool TenderFirst, string Label)> FacingOptions(Car locomotive) => new() { (false, "Front first"), (true, Turntables.BackFirst(locomotive)) };

  internal static void SetTenderFirst(Car locomotive, int index, bool tenderFirst)
  {
    Edit(locomotive, orders =>
    {
      if (index >= 0 && index < orders.Steps.Count) orders.Steps[index] = orders.Steps[index].WithTenderFirst(tenderFirst);
    });
  }

  internal static void SetExit(Car locomotive, int index, int? exit)
  {
    Edit(locomotive, orders =>
    {
      if (index >= 0 && index < orders.Steps.Count) orders.Steps[index] = orders.Steps[index].WithExit(exit);
    });
  }

  internal static string DescribeCut(OrderStep step)
  {
    if (step.Keep)
    {
      var kept = step.Count == 1 ? "1 car" : $"{step.Count} cars";
      return step.Side switch
      {
        CutSide.Front => $"Keep {kept} in front, leave the rest",
        CutSide.Rear => $"Keep {kept} behind, leave the rest",
        _ => $"Keep {kept}, leave the rest"
      };
    }
    if (step.Count == Maneuvers.AllCars) return $"Leave {AllCarsLabel(step.Side).ToLowerInvariant()}";
    var cars = step.Count == 1 ? "car" : $"{step.Count} cars";
    return step.Side switch
    {
      CutSide.Front => $"Leave the front {cars}",
      CutSide.Rear => $"Leave the rear {cars}",
      _ => $"Leave the last {cars}"
    };
  }

  private static string AllCarsLabel(CutSide side) => side == CutSide.Auto ? "All cars" : $"All {side.ToString().ToLowerInvariant()} cars";

  internal static IReadOnlyList<MenuItem> CutItems(BaseLocomotive locomotive)
  {
    var (front, rear) = Forecast.CarsAroundLater(locomotive);
    var items = front == 0 || rear == 0
      ? SideItems(locomotive, CutSide.Auto).ToList()
      : new List<MenuItem>
      {
        MenuItem.Submenu("Front", () => SideItems(locomotive, CutSide.Front)),
        MenuItem.Submenu("Rear", () => SideItems(locomotive, CutSide.Rear))
      };
    if (front > 0) items.Add(MenuItem.Action("Run around the cars in front", () => Run(() => AddRunAround(locomotive, CutSide.Front)), "Leave them, go around them and couple to their far end"));
    if (rear > 0) items.Add(MenuItem.Action("Run around the cars behind", () => Run(() => AddRunAround(locomotive, CutSide.Rear)), "Leave them, go around them and couple to their far end"));
    return items;
  }

  internal static void AddRunAround(Car locomotive, CutSide side)
  {
    Edit(locomotive, orders => orders.Add(OrderStep.RunAround(side)));
  }

  private static IReadOnlyList<MenuItem> SideItems(Car locomotive, CutSide side)
  {
    return CountItems(locomotive, side)
      .Append(MenuItem.Submenu("Keep", () => KeepItems(locomotive, side), "Keep the cars next to the engine, leave the rest"))
      .ToList();
  }

  private static IReadOnlyList<MenuItem> KeepItems(Car locomotive, CutSide side)
  {
    return Enumerable.Range(1, MaxCut)
      .Select(count => MenuItem.Action(count == 1 ? "Keep 1 car" : $"Keep {count} cars", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.Cut(count, side, true))))))
      .ToList();
  }

  private static IReadOnlyList<MenuItem> CountItems(Car locomotive, CutSide side)
  {
    var prefix = side == CutSide.Auto ? "Last" : side.ToString();
    return Enumerable.Range(1, MaxCut)
      .Select(count => MenuItem.Action(count == 1 ? $"{prefix} car" : $"{prefix} {count} cars", () => Run(() => AddCut(locomotive, count, side))))
      .Append(MenuItem.Action(AllCarsLabel(side), () => Run(() => AddCut(locomotive, Maneuvers.AllCars, side)), "Up to the first locomotive or tender"))
      .ToList();
  }

  internal static IReadOnlyList<MenuItem> PickUpItems(Car locomotive)
  {
    return new[]
      {
        MenuItem.Action("Couple back", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.CoupleBack()))), "To the cars this train left last"),
        MenuItem.Submenu("Couple to the cars left by", () => LeftByItems(locomotive), "An order in this list that leaves cars")
      }
      .Concat(Enumerable.Range(1, MaxCut)
      .Select(count => MenuItem.Action(count == 1 ? "1 car" : $"{count} cars", () => Run(() => AddPickUp(locomotive, count)), "From the nearest standing cars"))
      .Append(MenuItem.Action("All cars", () => Run(() => AddPickUp(locomotive, Maneuvers.AllCars)), "The whole cut of the nearest standing cars")))
      .ToList();
  }

  private static IReadOnlyList<MenuItem> LeftByItems(Car locomotive)
  {
    var orders = OrderList.Read(locomotive);
    var items = orders.Steps
      .Select((step, index) => (Step: step, Index: index))
      .Where(entry => entry.Step.LeavesCars)
      .Select(entry => MenuItem.Action($"Order {entry.Index + 1}", () => Run(() => AddCoupleTo(locomotive, entry.Index)), Describe(entry.Step)))
      .ToList();
    return items.Count > 0 ? items : new[] { MenuItem.Action("No order here leaves cars yet", null, "Add a Leave cars, Keep or Take order first", disabled: true) };
  }

  internal static void AddCoupleTo(Car locomotive, int index)
  {
    Edit(locomotive, orders =>
    {
      if (index < 0 || index >= orders.Steps.Count || !orders.Steps[index].LeavesCars) return;
      var id = orders.Steps[index].Id;
      if (id == null)
      {
        id = OrderStep.NewId();
        orders.Steps[index] = orders.Steps[index].WithId(id);
      }
      orders.Add(OrderStep.CoupleTo(id));
    });
  }

  internal static List<(int Count, string Label)> TakeOptions()
  {
    var options = new List<(int Count, string Label)> { (Maneuvers.AllCars, "Take all") };
    options.AddRange(Enumerable.Range(1, MaxCut).Select(count => (count, $"Take {count}")));
    options.Add((LeaveValue(0), "Take none"));
    options.Add((LeaveValue(OrderStep.LeaveAll), "Leave all"));
    options.AddRange(Enumerable.Range(1, MaxCut).Select(count => (LeaveValue(count), $"Leave {count}")));
    return options;
  }

  internal static int TakeValue(OrderStep step) => step.Leave.HasValue ? LeaveValue(step.Leave.Value) : step.Count;

  private static int LeaveValue(int leave) => -(leave + 1);

  internal static void SetTake(Car locomotive, int index, int value)
  {
    Edit(locomotive, orders =>
    {
      if (index < 0 || index >= orders.Steps.Count) return;
      var step = orders.Steps[index];
      orders.Steps[index] = value < 0 ? step.WithLeave(-value - 1) : step.WithTake(value);
    });
  }

  internal static readonly (CutSide Side, string Label)[] CoupleSides = { (CutSide.Auto, "Either end"), (CutSide.Front, "Front"), (CutSide.Rear, "Rear") };

  internal static void SetSide(Car locomotive, int index, CutSide side)
  {
    Edit(locomotive, orders =>
    {
      if (index < 0 || index >= orders.Steps.Count) return;
      orders.Steps[index] = orders.Steps[index].WithSide(side);
    });
  }

  internal static void AddPickUp(Car locomotive, int count)
  {
    Edit(locomotive, orders => orders.Add(OrderStep.PickUp(count)));
  }

  internal static void AddCut(Car locomotive, int count, CutSide side)
  {
    Edit(locomotive, orders => orders.Add(OrderStep.Cut(count, side)));
  }

  internal static void AddWaitLoad(Car locomotive)
  {
    Edit(locomotive, orders => orders.Add(OrderStep.WaitLoad()));
  }

  internal static IReadOnlyList<MenuItem> WaitItems(Car locomotive)
  {
    return new[]
    {
      MenuItem.Action("Until loaded", () => Run(() => AddWaitLoad(locomotive)), "Until every freight car is full"),
      MenuItem.Action("Until unloaded", () => Run(() => AddWaitUnload(locomotive)), "Until every freight car is empty"),
      MenuItem.Action("Until the coaches are full", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.WaitFull()))), "At a station, until every seat is taken; goes on if nobody boards for an hour"),
      MenuItem.Submenu("Until the train has", () => CarCounts.Select(count => MenuItem.Action(count == 1 ? "1 car" : $"{count} cars", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.WaitCars(count)))))).ToList(), "Until other engines have brought cars to it"),
      MenuItem.Action("Until not spotted", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.WaitSpotted()))), "Until no car of the train is at its waybill destination, so every car has been worked"),
      MenuItem.Action("Until repaired", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.WaitRepair()))), "On a repair track, until every car reaches its repair limit"),
      MenuItem.Submenu("Wait time", () => TimeItems(locomotive))
    };
  }

  private static IReadOnlyList<MenuItem> TimeItems(Car locomotive)
  {
    var morning = OrderStep.WaitMorning().WaitHour;
    return new[]
    {
      MenuItem.Action("Until tomorrow", () => Run(() => AddWaitDay(locomotive)), "Until the next day starts at midnight"),
      MenuItem.Action($"Until {Clock(morning)}", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.WaitMorning()))), "Until the interchange is first served, where Sleep wakes up"),
      MenuItem.Action("Until a time", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.WaitTime(NextHour())))), "Pick the time on the order, to run to a schedule"),
      MenuItem.Submenu("Minutes", () => WaitMinuteOptions.Select(minutes => MenuItem.Action($"{minutes} minutes", () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.WaitMinutes(minutes)))))).ToList()),
      MenuItem.Submenu("Hours", () => WaitHourOptions.Select(hours => MenuItem.Action(Hours(hours), () => Run(() => AddWaitHours(locomotive, hours)))).ToList())
    };
  }

  private static string Clock(int hour) => new GameDateTime(0, hour).TimeString();

  internal static readonly List<string> HourLabels = Enumerable.Range(0, 24).Select(hour => hour.ToString()).ToList();

  internal static readonly int[] MinuteOptions = Enumerable.Range(0, 12).Select(step => step * 5).ToArray();

  internal static string ClockMinute(int minuteOfDay) => $"{minuteOfDay / 60}:{minuteOfDay % 60:D2}";

  private static readonly int[] CarCounts = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 15, 20, 25, 30 };

  internal static string CarsProgress(BaseLocomotive locomotive) => $"{Maneuvers.CarCount(locomotive)} now";

  internal static void SetFullTime(Car locomotive, int index, int minuteOfDay)
  {
    Edit(locomotive, orders =>
    {
      if (index >= 0 && index < orders.Steps.Count) orders.Steps[index] = orders.Steps[index].WithFullTime(minuteOfDay);
    });
  }

  internal static void ClearDone(Car locomotive)
  {
    Edit(locomotive, orders => orders.ClearDone());
  }

  internal static int NextHour() => (OrderStep.Minute(TimeWeather.Now) / 60 + 1) % 24 * 60;

  internal static void SetTime(Car locomotive, int index, int minuteOfDay)
  {
    Edit(locomotive, orders =>
    {
      if (index < 0 || index >= orders.Steps.Count) return;
      var step = orders.Steps[index];
      if (step.Kind == StepKind.WaitTime) orders.Steps[index] = step.WithTime(minuteOfDay);
      else if (step.Kind == StepKind.GoBack) orders.Steps[index] = step.WithGoBackTime(minuteOfDay);
    });
  }

  internal static bool HasTime(OrderStep step) => step.Kind == StepKind.WaitTime || (step.Kind == StepKind.GoBack && !step.Times.HasValue);

  private static string GoBackCondition(OrderStep step) => step.Times.HasValue ? $", {(step.Times.Value == 1 ? "once" : $"{step.Times.Value} times")}" : $" until {ClockMinute(step.Count)}";

  internal static IReadOnlyList<MenuItem> GoBackItems(Car locomotive)
  {
    var orders = OrderList.Read(locomotive);
    var items = orders.Steps.Count == 0
      ? new List<MenuItem> { MenuItem.Action("Add some orders first", null, "Go back repeats orders already in the list", disabled: true) }
      : orders.Steps.Select((step, index) => MenuItem.Submenu($"{index + 1}. {RowText(step, orders)}", () => GoBackChoices(locomotive, index))).ToList();
    var jobs = SavedJobs.All();
    items.Add(jobs.Count == 0
      ? MenuItem.Action("Run a saved job", null, "No saved jobs yet", disabled: true)
      : MenuItem.Submenu("Run a saved job", () => jobs.Select(job => MenuItem.Action(job.Name, () => Run(() => Edit(locomotive, list => list.Add(OrderStep.RunJob(job.Name)))), "When the orders get here, they change to this job")).ToList(), "Hand over to a saved job"));
    return items;
  }

  internal static string SeatsProgress(Car locomotive)
  {
    var (riders, seats) = Passengers.Seats(locomotive);
    return seats == 0 ? "no passenger cars" : $"{riders} of {seats} seats";
  }

  internal static string SpottedProgress(Car locomotive)
  {
    var spotted = Loads.Spotted(locomotive);
    return spotted == 0 ? "none spotted" : spotted == 1 ? "1 car spotted" : $"{spotted} cars spotted";
  }

  private static IReadOnlyList<MenuItem> GoBackChoices(Car locomotive, int index)
  {
    var items = new List<MenuItem>
    {
      MenuItem.Action("Until a time", () => Run(() => AddGoBack(locomotive, index, id => OrderStep.GoBackUntil(id, NextHour()))), "Go back until that time, then go on; pick the time on the order")
    };
    items.Add(MenuItem.Submenu("Times", () => GoBackTimes.Select(times => MenuItem.Action(times == 1 ? "Once" : $"{times} times", () => Run(() => AddGoBack(locomotive, index, id => OrderStep.GoBackTimes(id, times))))).ToList()));
    return items;
  }

  private static void AddGoBack(Car locomotive, int index, Func<string, OrderStep> create)
  {
    Edit(locomotive, orders =>
    {
      if (index < 0 || index >= orders.Steps.Count) return;
      var id = orders.Steps[index].Id;
      if (id == null)
      {
        id = OrderStep.NewId();
        orders.Steps[index] = orders.Steps[index].WithId(id);
      }
      orders.Add(create(id));
    });
  }

  private static string Hours(int hours) => hours == 1 ? "1 hour" : $"{hours} hours";

  internal static void AddWaitHours(Car locomotive, int hours)
  {
    Edit(locomotive, orders => orders.Add(OrderStep.WaitHours(hours)));
  }

  internal static IReadOnlyList<MenuItem> StationItems(Car locomotive)
  {
    var items = new List<MenuItem>();
    var trains = TimetableTrains.All();
    if (trains.Count > 0) items.Add(MenuItem.Submenu("Timetable train", () => TimetableItems(locomotive), "Run the next orders as a train of the game's timetable"));
    var stops = Passengers.Available();
    if (stops.Count == 0) items.Add(MenuItem.Action("No stations", () => { }, null, true));
    items.AddRange(stops.Select(stop =>
    {
      var id = stop.identifier;
      return MenuItem.Action(stop.DisplayName, () => Run(() => AddStation(locomotive, id)));
    }));
    return items;
  }

  private static IReadOnlyList<MenuItem> TimetableItems(Car locomotive)
  {
    return TimetableOptions().Select(option => MenuItem.Action(option.Label, () => Run(() => Edit(locomotive, orders => orders.Add(OrderStep.ForTimetable(option.Mode, option.Symbol)))), option.Mode switch
    {
      OrderStep.TimetableNext => "The train after its current one, picked when the order runs",
      OrderStep.TimetableNone => "Stop being a timetable train",
      _ => null
    })).ToList();
  }

  internal static List<(int Mode, string Symbol, string Label)> TimetableOptions(OrderStep step = null)
  {
    var options = new List<(int Mode, string Symbol, string Label)> { (OrderStep.TimetableNext, null, "Next train"), (OrderStep.TimetableNone, null, "None") };
    options.AddRange(TimetableTrains.All().Select(train => (OrderStep.TimetableTrain, train.Name, TimetableTrains.Label(train))));
    if (step != null && step.Count == OrderStep.TimetableTrain && !options.Any(option => option.Mode == OrderStep.TimetableTrain && option.Symbol == step.Symbol))
    {
      options.Add((OrderStep.TimetableTrain, step.Symbol, $"{step.Symbol} (not in the timetable)"));
    }
    return options;
  }

  internal static int TimetableChoice(OrderStep step, List<(int Mode, string Symbol, string Label)> options) => options.FindIndex(option => option.Mode == step.Count && (option.Mode != OrderStep.TimetableTrain || option.Symbol == step.Symbol));

  internal static void SetTimetable(Car locomotive, int index, int mode, string symbol)
  {
    Edit(locomotive, orders =>
    {
      if (index >= 0 && index < orders.Steps.Count) orders.Steps[index] = orders.Steps[index].WithTimetable(mode, symbol);
    });
  }

  internal static string TimetableNote(Car locomotive, OrderList orders, int index)
  {
    try
    {
      var step = orders.Steps[index];
      if (step.Kind != StepKind.Station) return null;
      var train = TimetableTrains.At(locomotive, orders, index, out var known);
      if (!known || train == null || TimetableTrains.StopsAt(train, step.StationId)) return null;
      return $"<color=#FFA040>not a stop of Train {train.DisplayStringShort}</color>";
    }
    catch (Exception)
    {
      return null;
    }
  }

  internal static void AddStation(Car locomotive, string stationId)
  {
    Edit(locomotive, orders => orders.Add(OrderStep.ToStation(stationId)));
  }

  internal static IReadOnlyList<MenuItem> RefuelItems(BaseLocomotive locomotive)
  {
    var fuelCar = Fuel.FuelCar(locomotive);
    if (Fuel.Slots(fuelCar).Count == 0) return new[] { MenuItem.Action(fuelCar == null ? "No tender coupled" : "Nothing to refuel", () => { }, null, true) };
    var stops = Fuel.StopsFor(fuelCar);
    if (stops.Count == 0) return new[] { MenuItem.Action("No fuel loaders available", () => { }, null, true) };
    var origin = locomotive.GetCenterPosition(Track.Graph.Shared.Current);
    var entries = new List<(int Group, float Distance, MenuItem Item)>();
    foreach (var pair in Fuel.Pairs(stops))
    {
      var ids = pair.Select(stop => stop.Id).ToList();
      var distance = pair.Min(stop => Away(origin, stop));
      entries.Add((0, distance, MenuItem.Action(Fuel.Join(pair.Select(stop => stop.LoadName), true), () => Run(() => AddRefuel(locomotive, ids)), Where(pair[0].Town, Fuel.Distance(distance)))));
    }
    foreach (var stop in stops)
    {
      var id = stop.Id;
      var distance = Away(origin, stop);
      entries.Add((1, distance, MenuItem.Action(Fuel.Label(stop), () => Run(() => AddRefuel(locomotive, new[] { id })), Where(stop.Town, Fuel.Distance(distance)))));
    }
    return entries.OrderBy(entry => entry.Group).ThenBy(entry => entry.Distance).Select(entry => entry.Item).ToList();
  }

  private static float Away(Vector3 origin, FuelStop stop) => Vector3.Distance(new Vector3(origin.x, 0f, origin.z), new Vector3(stop.Point.x, 0f, stop.Point.z));

  private static string Where(string town, string text) => string.IsNullOrEmpty(town) ? text : $"{town}, {text}";

  internal static void AddRefuel(Car locomotive, IEnumerable<string> loaderIds)
  {
    Edit(locomotive, orders => orders.Add(OrderStep.Refuel(loaderIds, OrderStep.DefaultBelow)));
  }

  internal static string BelowLabel(int below) => below >= Fuel.Always ? "Always" : $"{below}%";

  internal static void SetBelow(Car locomotive, int index, int below)
  {
    Edit(locomotive, orders =>
    {
      if (index >= 0 && index < orders.Steps.Count) orders.Steps[index] = orders.Steps[index].WithBelow(below);
    });
  }

  internal static void AddWaitUnload(Car locomotive)
  {
    Edit(locomotive, orders => orders.Add(OrderStep.WaitUnload()));
  }

  internal static void AddWaitDay(Car locomotive)
  {
    Edit(locomotive, orders => orders.Add(OrderStep.WaitDay()));
  }

  internal static string TimeLeft(OrderStep step)
  {
    var now = TimeWeather.Now;
    var seconds = (step.UntilMinute ?? step.UntilFrom(now)) * 60.0 - now.TotalSeconds;
    if (seconds <= 0) return "now";
    return $"{GameDateTimeInterval.DeltaStringMinutes(Mathf.CeilToInt((float)(seconds / 60)), GameDateTimeInterval.Style.Short)} left";
  }

  internal static string LoadProgress(Car locomotive, bool unloading)
  {
    var load = Loads.Measure(locomotive);
    if (load.Total == 0) return "no freight cars";
    var text = unloading ? $"{load.Empty} of {load.Total} empty" : $"{load.Full} of {load.Total} full";
    var waiting = unloading ? load.Emptied - load.Empty : load.Filled - load.Full;
    return waiting > 0 ? $"{text}, {waiting} waiting for a waybill" : text;
  }

  internal static void SetRunning(Car locomotive, bool running)
  {
    Edit(locomotive, orders =>
    {
      if (running)
      {
        orders.Start();
        return;
      }
      orders.Running = false;
      orders.Status = "Paused";
    });
  }

  internal static void SetRepeat(Car locomotive, bool repeat)
  {
    Edit(locomotive, orders => orders.Repeat = repeat);
  }

  internal static void SetPassSignals(Car locomotive, bool pass)
  {
    Edit(locomotive, orders => orders.PassSignals = pass);
  }

  internal static void Skip(Car locomotive)
  {
    Edit(locomotive, orders =>
    {
      if (orders.Advance()) orders.Finish();
    });
  }

  internal static void Remove(Car locomotive, int index)
  {
    Edit(locomotive, orders => orders.RemoveAt(index));
  }

  internal static void Move(Car locomotive, int index, int offset)
  {
    Edit(locomotive, orders => orders.Move(index, offset));
  }

  internal static void SetSmart(Car locomotive, int index, bool smart)
  {
    Edit(locomotive, orders =>
    {
      if (index >= 0 && index < orders.Steps.Count) orders.Steps[index] = orders.Steps[index].WithSmart(smart);
    });
  }

  internal static void Clear(Car locomotive)
  {
    Edit(locomotive, orders =>
    {
      orders.Clear();
      orders.Repeat = false;
      orders.Running = false;
      orders.Status = null;
    });
  }

  internal static bool HasCopy => _copied.Count > 0;

  internal static string CopyDescription => $"{Orders(_copied.Count)} copied from {_copiedFrom}";

  internal static void Copy(Car locomotive)
  {
    var orders = OrderList.Read(locomotive);
    if (orders.Steps.Count == 0) return;
    _copied = orders.Steps.Select(step => step.Fresh()).ToList();
    _copiedRepeat = orders.Repeat;
    _copiedPassSignals = orders.PassSignals;
    _copiedFrom = locomotive.DisplayName;
    Toast.Present($"Copied {Orders(_copied.Count)} from {_copiedFrom}", ToastPosition.Bottom);
    OrdersWindow.RebuildAll();
  }

  internal static void Paste(Car locomotive)
  {
    if (_copied.Count == 0) return;
    Edit(locomotive, orders =>
    {
      if (orders.Steps.Count == 0)
      {
        orders.Repeat = _copiedRepeat;
        orders.PassSignals = _copiedPassSignals;
      }
      foreach (var step in OrderStep.Renumbered(_copied)) orders.Add(step);
    });
    Toast.Present($"Pasted {Orders(_copied.Count)} into {locomotive.DisplayName}", ToastPosition.Bottom);
  }

  internal static void ResetCopy()
  {
    _copied = new List<OrderStep>();
    _copiedRepeat = false;
    _copiedPassSignals = false;
    _copiedFrom = null;
  }

  private static string Orders(int count) => count == 1 ? "1 order" : $"{count} orders";

  internal static string DefaultJobName(OrderList orders)
  {
    var names = new List<string>();
    foreach (var step in orders.Steps)
    {
      var name = step.Kind switch
      {
        StepKind.Station => Passengers.Name(step.StationId),
        StepKind.Move when step.Waypoint.HasValue && !step.IsCouple => Places.NameFor(step.Waypoint.Value.LocationString),
        _ => null
      };
      if (name != null && name.EndsWith(" waypoint")) name = name.Substring(0, name.Length - " waypoint".Length);
      if (string.IsNullOrEmpty(name) || name == "waypoint" || (names.Count > 0 && names[names.Count - 1] == name)) continue;
      names.Add(name);
    }
    if (names.Count == 0) return "My job";
    var text = string.Join(" - ", names.Take(4));
    if (names.Count > 4) text += " ...";
    return text.Length > SavedJobs.NameLimit ? text.Substring(0, SavedJobs.NameLimit).TrimEnd() : text;
  }

  internal static string JobLine(SavedJob job)
  {
    var details = Orders(job.Steps.Count) + (job.Repeat ? ", repeats" : "");
    return $"{job.Name} <alpha=#99>{details}";
  }

  internal static string JobTooltip(SavedJob job)
  {
    var lines = job.Steps.Take(12).Select((step, index) => $"{index + 1}. {Describe(step)}").ToList();
    if (job.Steps.Count > 12) lines.Add($"and {job.Steps.Count - 12} more");
    if (job.Repeat) lines.Add("Repeats");
    if (job.PassSignals) lines.Add("Smart signals");
    if (job.NamesCars) lines.Add("<alpha=#99>Its couple orders name cars of the game it was saved in; anywhere else they pause.");
    return string.Join("\n", lines);
  }

  internal static void SaveJob(Car locomotive, string name)
  {
    var orders = OrderList.Read(locomotive);
    if (orders.Steps.Count == 0) return;
    name = string.IsNullOrWhiteSpace(name) ? DefaultJobName(orders) : name.Trim();
    if (name.Length > SavedJobs.NameLimit) name = name.Substring(0, SavedJobs.NameLimit).TrimEnd();
    var job = new SavedJob(name, orders.Repeat, orders.PassSignals, orders.Steps.Select(step => step.Fresh()).ToList());
    var replaced = SavedJobs.Save(job);
    Toast.Present(replaced ? $"Updated the saved job \"{name}\" ({Orders(job.Steps.Count)})" : $"Saved \"{name}\" ({Orders(job.Steps.Count)})", ToastPosition.Bottom);
    OrdersWindow.RebuildAll();
  }

  internal static bool LoadJob(Car locomotive, string name, bool replace)
  {
    var job = SavedJobs.Find(name);
    if (job == null) return false;
    if (replace && OrderList.Read(locomotive).Running)
    {
      Toast.Present("Pause the orders first", ToastPosition.Bottom);
      return false;
    }
    Edit(locomotive, orders =>
    {
      if (replace)
      {
        orders.Clear();
        orders.Status = null;
      }
      if (orders.Steps.Count == 0)
      {
        orders.Repeat = job.Repeat;
        orders.PassSignals = job.PassSignals;
      }
      foreach (var step in OrderStep.Renumbered(job.Steps)) orders.Add(step);
    });
    Toast.Present(replace ? $"Loaded \"{job.Name}\" into {locomotive.DisplayName}" : $"Added \"{job.Name}\" to {locomotive.DisplayName}'s orders", ToastPosition.Bottom);
    return true;
  }

  internal static void DeleteJob(string name)
  {
    SavedJobs.Delete(name);
    Toast.Present($"Deleted the saved job \"{name}\"", ToastPosition.Bottom);
    OrdersWindow.RebuildAll();
  }

  internal static void Run(Action action)
  {
    try
    {
      action();
    }
    catch (Exception exception)
    {
      TrainOrdersMod.Log?.Error(exception, "Train Orders action failed");
      Toast.Present("Train Orders: that didn't work. See the Message Log.", ToastPosition.Bottom);
    }
  }

  private static void Edit(Car locomotive, Action<OrderList> change)
  {
    var orders = OrderList.Read(locomotive);
    change(orders);
    orders.Write(locomotive);
  }

  private static string CarName(string carId)
  {
    return TrainController.Shared != null && TrainController.Shared.TryGetCarForId(carId, out var car) && car != null ? car.DisplayName : carId;
  }
}
