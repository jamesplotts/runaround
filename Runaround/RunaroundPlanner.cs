using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Model;
using Model.AI;
using Model.AI.Waypoints;
using Track;
using Track.Search;
using UI.EngineControls;

namespace Runaround
{
    internal sealed class RunaroundPlan
    {
        public BaseLocomotive Controller;
        public List<Car> Power;
        public List<Car> Cars;
        public Car PowerEdge;
        public Car NearCar;
        public Car.LogicalEnd PowerCutEnd;
        public Car.LogicalEnd NearCutEnd;
        public Car FarCar;
        public bool AwayForward;
        public int SpeedMph;
        public OrderWaypoint Waypoint;
    }

    // Analyzes the consist and verifies a clear runaround path around the coupled cars
    // before anything is uncoupled.
    internal static class RunaroundPlanner
    {
        private const int DefaultSpeedMph = 15;

        private static readonly PropertyInfo IsMuEnabledProperty =
            typeof(BaseLocomotive).GetProperty("IsMuEnabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static readonly MethodInfo CheckForCarAtLocationMethod =
            typeof(TrainController).GetMethod("CheckForCarAtLocation", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        public static bool IsPower(Car car) => car != null && (car.IsLocomotive || car.CarType.IsTender);

        private static bool IsMuEnabled(BaseLocomotive loco) =>
            loco != null && IsMuEnabledProperty != null && (bool)IsMuEnabledProperty.GetValue(loco);

        private static Car CheckForCarAtLocation(TrainController trains, Location location, float tolerance)
        {
            if (trains == null || CheckForCarAtLocationMethod == null)
                return null;
            return CheckForCarAtLocationMethod.Invoke(trains, new object[] { location, tolerance }) as Car;
        }

        public static bool TryPlan(BaseLocomotive selectedLoco, out RunaroundPlan plan, out string reason)
        {
            plan = null;
            reason = null;

            Graph graph = Graph.Shared;
            TrainController trains = TrainController.Shared;
            if (selectedLoco == null || selectedLoco.IsInBardo || selectedLoco.set == null || graph == null || trains == null)
            {
                reason = "Cannot run around right now.";
                return false;
            }

            List<Car> all = selectedLoco.EnumerateCoupled(Car.LogicalEnd.A).ToList();
            int locoIdx = all.IndexOf(selectedLoco);
            if (locoIdx < 0)
            {
                reason = "Cannot run around right now.";
                return false;
            }

            if (all.Any(c => c.IsDerailed))
            {
                reason = "Cannot run around: a car in the consist is derailed.";
                return false;
            }

            // Keep all coupled locomotives and tenders together as one power lash-up.
            int powerStart = locoIdx;
            int powerEnd = locoIdx;
            while (powerStart > 0 && IsPower(all[powerStart - 1]))
                powerStart--;
            while (powerEnd + 1 < all.Count && IsPower(all[powerEnd + 1]))
                powerEnd++;

            if (powerStart == 0 && powerEnd == all.Count - 1)
            {
                reason = "No cars coupled to run around.";
                return false;
            }
            if (powerStart > 0 && powerEnd < all.Count - 1)
            {
                reason = "Cannot run around: cars are coupled on both sides.";
                return false;
            }

            bool powerAtA = powerStart == 0;
            List<Car> power = all.GetRange(powerStart, powerEnd - powerStart + 1);
            List<Car> cars = powerAtA
                ? all.GetRange(powerEnd + 1, all.Count - powerEnd - 1)
                : all.GetRange(0, powerStart);

            // If a trailing MU slave was selected, drive with the controlling unit in the lash-up.
            BaseLocomotive controller = !IsMuEnabled(selectedLoco) && selectedLoco.AutoEngineerPlanner != null
                ? selectedLoco
                : power.OfType<BaseLocomotive>().FirstOrDefault(b => !IsMuEnabled(b) && b.AutoEngineerPlanner != null);
            if (controller == null)
            {
                reason = "Cannot run around: MU is enabled on all locomotives in the lash-up.";
                return false;
            }

            if (!controller.IsStopped())
            {
                reason = "Stop the locomotive before running around.";
                return false;
            }

            Car powerEdge = powerAtA ? power[power.Count - 1] : power[0];
            Car nearCar = powerAtA ? cars[0] : cars[cars.Count - 1];
            Car farCar = powerAtA ? cars[cars.Count - 1] : cars[0];
            Car.LogicalEnd farLogicalEnd = powerAtA ? Car.LogicalEnd.B : Car.LogicalEnd.A;
            Car.End farCarEnd = farCar.LogicalToEnd(farLogicalEnd);

            if (!TryGetDisconnectEnds(powerEdge, nearCar, out Car.LogicalEnd powerCutEnd, out Car.LogicalEnd nearCutEnd))
            {
                reason = "Cannot disconnect the locomotive from the cars.";
                return false;
            }
            if (farCar[farLogicalEnd].IsCoupled)
            {
                reason = "Cannot run around: the opposite end of the train is not open.";
                return false;
            }

            // Start from the open end of the power lash-up (facing away from the cut-off cars).
            float powerLength = AutoEngineerPlanner.CalculateTotalLength(power);
            ConsistEnd startEnd = powerAtA ? ConsistEnd.A : ConsistEnd.B;
            Location start = powerAtA
                ? power[0].WheelBoundsA
                : power[power.Count - 1].WheelBoundsB.Flipped();
            bool awayForward = controller.EndToLogical(Car.End.F) == (powerAtA ? Car.LogicalEnd.A : Car.LogicalEnd.B);

            var powerConsistEnds = new List<Location>(power.Count * 2);
            foreach (Car c in power)
            {
                powerConsistEnds.Add(c.LocationA);
                powerConsistEnds.Add(c.LocationB);
            }

            Location mark = PosedWaypoint.CouplerMark(graph, farCar, farCarEnd);
            BodyToward bodyToward = WaypointPose.ToBodyToward(PosedWaypoint.CouplerBodySide(mark));
            Location intoBody = WaypointPose.IntoBody(mark, bodyToward);

            var ignored = new HashSet<Car>(power);
            var impasse = new HashSet<Car>();
            if (CheckForCarAtLocationMethod != null)
            {
                Car carAtMark = CheckForCarAtLocation(trains, mark, 1f);
                if (carAtMark != null && carAtMark.id == farCar.id)
                {
                    impasse.Add(carAtMark);
                }
                else
                {
                    reason = "Cannot run around: the opposite coupler is blocked.";
                    return false;
                }
            }
            else
            {
                impasse.Add(farCar);
            }

            if (!TryBuildAndVerifyWaypoint(graph, start, startEnd, powerLength, powerConsistEnds, ignored, impasse,
                    mark, bodyToward, intoBody, farCar, farCarEnd, out OrderWaypoint waypoint, out string failReason))
            {
                reason = "Cannot run around: " + (string.IsNullOrEmpty(failReason)
                    ? "no clear runaround path to the opposite end."
                    : failReason);
                return false;
            }

            var ae = new AutoEngineerOrdersHelper(controller, new AutoEngineerPersistence(controller.KeyValueObject));
            int speedMph = ae.Orders.MaxSpeedMph > 0 ? ae.Orders.MaxSpeedMph : DefaultSpeedMph;

            plan = new RunaroundPlan
            {
                Controller = controller,
                Power = power,
                Cars = cars,
                PowerEdge = powerEdge,
                NearCar = nearCar,
                PowerCutEnd = powerCutEnd,
                NearCutEnd = nearCutEnd,
                FarCar = farCar,
                AwayForward = awayForward,
                SpeedMph = speedMph,
                Waypoint = waypoint
            };
            return true;
        }

        private static bool TryBuildAndVerifyWaypoint(
            Graph graph,
            Location start,
            ConsistEnd startEnd,
            float powerLength,
            List<Location> powerConsistEnds,
            HashSet<Car> ignored,
            HashSet<Car> impasse,
            Location mark,
            BodyToward bodyToward,
            Location intoBody,
            Car farCar,
            Car.End farCarEnd,
            out OrderWaypoint waypoint,
            out string failReason)
        {
            waypoint = default;
            failReason = null;

            // Attempt 1: walk out from the far coupler along current switch linings.
            var turns1 = new List<JunctionTurn>();
            PlacementResult place1 = TrackPlacement.Walk(graph, intoBody, powerLength, null, null, turns1);
            if (place1.IsComplete)
            {
                OrderWaypoint candidate1 = PosedWaypoint.FromPlacement(
                    mark, WaypointEnd.Nearest, bodyToward, place1, turns1, farCar.id, farCarEnd);
                if (TryVerifyRoute(graph, start, startEnd, powerLength, powerConsistEnds, ignored, impasse, mark, candidate1, out failReason))
                {
                    waypoint = candidate1;
                    return true;
                }
            }
            else
            {
                failReason = TrackPlacement.Explain(place1.Outcome);
            }

            // Attempt 2: if a switch behind the far car was lined into a stub or blocked branch,
            // discover the arrival turns from an unposed search and walk placement along them.
            var observeTurnsAt = new HashSet<string>();
            TrackPlacement.JunctionsWithin(graph, mark, powerLength, observeTurnsAt);
            var unposedSteps = new List<RouteSearch.Step>();
            bool foundUnposed = RouteSearch.FindRoute(
                graph, start, mark, HeuristicCosts.AutoEngineer, unposedSteps, out RouteSearch.Metrics unposedMetrics,
                true, powerLength, 0f, 5000, ignored, impasse, null, false, startEnd, null, powerConsistEnds, observeTurnsAt);
            if (foundUnposed && unposedMetrics.ArrivalTurns != null && unposedMetrics.ArrivalTurns.Count > 0)
            {
                var turns2 = new List<JunctionTurn>();
                PlacementResult place2 = TrackPlacement.Walk(graph, intoBody, powerLength, unposedMetrics.ArrivalTurns, null, turns2);
                if (place2.IsComplete && !turns2.SequenceEqual(turns1))
                {
                    OrderWaypoint candidate2 = PosedWaypoint.FromPlacement(
                        mark, WaypointEnd.Nearest, bodyToward, place2, turns2, farCar.id, farCarEnd);
                    if (TryVerifyRoute(graph, start, startEnd, powerLength, powerConsistEnds, ignored, impasse, mark, candidate2, out string reason2))
                    {
                        waypoint = candidate2;
                        failReason = null;
                        return true;
                    }
                    if (!string.IsNullOrEmpty(reason2))
                        failReason = reason2;
                }
            }

            return false;
        }

        // Mirrors AutoEngineerPlanner.TryPlanRoute's two-pass search using only the power lash-up,
        // so the still-coupled cars are treated as standing obstacles to route around.
        private static bool TryVerifyRoute(
            Graph graph,
            Location start,
            ConsistEnd startEnd,
            float powerLength,
            List<Location> powerConsistEnds,
            HashSet<Car> ignored,
            HashSet<Car> impasse,
            Location mark,
            OrderWaypoint wp,
            out string failReason)
        {
            failReason = null;

            var goals = new List<WaypointGoal>();
            IReadOnlyList<JunctionTurn> requiredTurns = wp.HasPlacement
                ? (wp.RequiredTurns ?? Array.Empty<JunctionTurn>())
                : null;
            float bodyLength = wp.HasPlacement ? wp.BodyLength : powerLength;
            if (!WaypointPose.TryEnumerateGoals(
                    graph, mark, PosedWaypoint.ToConsistEnd(wp.ArrivingEnd), wp.BodyToward,
                    bodyLength, goals, out PlacementOutcome outcome, requiredTurns))
            {
                failReason = TrackPlacement.Explain(outcome);
                return false;
            }

            // Pass 1: empty-track search to confirm geometry and collect CTC limit switches.
            var route1 = new List<RouteSearch.Step>();
            bool ok1 = RouteSearch.FindRoute(
                graph, start, goals, HeuristicCosts.AutoEngineer, route1, out RouteSearch.Metrics m1,
                false, powerLength, 0f, 10000, null, null, null, false, startEnd, powerConsistEnds);
            if (!ok1)
            {
                failReason = "no track path to the opposite end.";
                return false;
            }

            var limitSwitchIds = new HashSet<string>();
            foreach (RouteSearch.Step step in route1)
            {
                if (step.HasFlag(RouteSearch.StepFlag.EnterCTCSwitch) && step.Node != null)
                    limitSwitchIds.Add(step.Node.id);
            }

            // Pass 2: live-track search with the cars as obstacles and the far car as the coupling impasse.
            var route2 = new List<RouteSearch.Step>();
            bool ok2 = RouteSearch.FindRoute(
                graph, start, goals, HeuristicCosts.AutoEngineer, route2, out RouteSearch.Metrics m2,
                true, powerLength, 0f, 10000, ignored, impasse, limitSwitchIds, false, startEnd, powerConsistEnds);
            if (!ok2 || m2.Distance < 1f || m2.GoalIndex < 0)
            {
                failReason = "no clear runaround path around the cars.";
                return false;
            }

            return true;
        }

        private static bool EndFacing(Car car, Car other, out Car.LogicalEnd end)
        {
            end = Car.LogicalEnd.A;
            if (car == null || other == null || car.set == null)
                return false;
            if (car.CoupledTo(Car.LogicalEnd.A) == other)
                return true;
            end = Car.LogicalEnd.B;
            return car.CoupledTo(Car.LogicalEnd.B) == other;
        }

        private static bool TryGetDisconnectEnds(Car car, Car neighbor, out Car.LogicalEnd end, out Car.LogicalEnd neighborEnd)
        {
            end = Car.LogicalEnd.A;
            neighborEnd = Car.LogicalEnd.A;
            if (car == null || neighbor == null || car.set == null || neighbor.set == null)
                return false;
            if (!EndFacing(car, neighbor, out end) || !EndFacing(neighbor, car, out neighborEnd))
                return false;
            if (car.RequiresConnectionToEnd(car.LogicalToEnd(end)) || neighbor.RequiresConnectionToEnd(neighbor.LogicalToEnd(neighborEnd)))
                return false;
            return true;
        }
    }
}
