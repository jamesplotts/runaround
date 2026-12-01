using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game.Messages;
using Game.State;
using Model;
using Model.AI;
using UI.Common;
using UI.EngineControls;
using UnityEngine;

namespace Runaround
{
    // Executes a planned runaround: disconnects the cars, sets the Auto Engineer coupling
    // waypoint to the opposite end, then reconnects air hoses and releases handbrakes once coupled.
    internal sealed class RunaroundRunner : MonoBehaviour
    {
        private const float UncoupleTimeoutSeconds = 3f;
        private const float WaypointClearGraceSeconds = 2.5f;
        private const float PollIntervalSeconds = 0.25f;

        private static readonly MethodInfo UpdateCarsMethod =
            typeof(AutoEngineerPlanner).GetMethod("UpdateCars", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static RunaroundRunner _instance;
        private readonly Dictionary<string, (int id, Coroutine routine)> _active = new Dictionary<string, (int, Coroutine)>();
        private int _nextRunId;

        private void Awake()
        {
            _instance = this;
        }

        private void OnDestroy()
        {
            StopAll();
            if (_instance == this)
                _instance = null;
        }

        public static void Reset()
        {
            _instance?.StopAll();
        }

        private void StopAll()
        {
            foreach ((int _, Coroutine routine) in _active.Values)
            {
                if (routine != null)
                    StopCoroutine(routine);
            }
            _active.Clear();
        }

        public static void StartRunaround(BaseLocomotive selectedLoco)
        {
            if (_instance == null)
                return;
            if (!RunaroundPlanner.TryPlan(selectedLoco, out RunaroundPlan plan, out string reason))
            {
                ModEntry.Log?.Info($"Runaround: refused for {selectedLoco?.DisplayName ?? "(null)"} — {reason}");
                Toast.Present(reason);
                return;
            }

            // Cancel any previous runaround watcher on this locomotive.
            if (_instance._active.TryGetValue(plan.Controller.id, out (int id, Coroutine routine) prev) && prev.routine != null)
                _instance.StopCoroutine(prev.routine);

            // Clear any prior waypoint before cutting so the locomotive stays put while uncoupling.
            var ae = new AutoEngineerOrdersHelper(plan.Controller, new AutoEngineerPersistence(plan.Controller.KeyValueObject));
            if (ae.Mode == AutoEngineerMode.Waypoint && ae.Orders.Waypoint.HasValue)
                ae.ClearWaypoint();

            Disconnect(plan);
            ModEntry.Log?.Info($"Runaround: {plan.Controller.DisplayName} uncoupled from {plan.NearCar.DisplayName}, heading around {plan.Cars.Count} car(s) to couple onto {plan.FarCar.DisplayName}.");
            int runId = ++_instance._nextRunId;
            Coroutine routine = _instance.StartCoroutine(_instance.Run(plan, runId));
            _instance._active[plan.Controller.id] = (runId, routine);
        }

        // Closes both angle cocks so neither side dumps its air, disconnects the gladhands,
        // pulls the cut lever, and sets handbrakes on the cut-off cars so they stay put.
        private static void Disconnect(RunaroundPlan plan)
        {
            Car unit = plan.PowerEdge;
            Car other = plan.NearCar;
            unit.ApplyEndGearChange(plan.PowerCutEnd, Car.EndGearStateKey.Anglecock, 0f);
            other.ApplyEndGearChange(plan.NearCutEnd, Car.EndGearStateKey.Anglecock, 0f);
            if (unit.set == other.set && (unit[plan.PowerCutEnd].IsAirConnected || other[plan.NearCutEnd].IsAirConnected))
                StateManager.ApplyLocal(new SetGladhandsConnected(unit.id, other.id, false));
            unit.ApplyEndGearChange(plan.PowerCutEnd, Car.EndGearStateKey.CutLever, 1f);

            foreach (Car car in plan.Cars)
            {
                if (!RunaroundPlanner.IsPower(car))
                    car.SetHandbrake(true);
            }
        }

        private IEnumerator Run(RunaroundPlan plan, int runId)
        {
            BaseLocomotive loco = plan.Controller;
            Car farCar = plan.FarCar;
            string locoId = loco.id;

            try
            {
                // Wait for the physics/integration step to separate the consist before issuing the waypoint.
                float deadline = Time.realtimeSinceStartup + UncoupleTimeoutSeconds;
                while (Time.realtimeSinceStartup < deadline)
                {
                    if (loco == null || loco.IsInBardo || farCar == null || farCar.IsInBardo)
                        yield break;
                    if (plan.PowerEdge.CoupledTo(plan.PowerCutEnd) == null && !loco.EnumerateCoupled().Contains(plan.NearCar))
                        break;
                    yield return new WaitForFixedUpdate();
                }

                if (loco == null || loco.IsInBardo || farCar == null || farCar.IsInBardo)
                    yield break;

                if (plan.PowerEdge.CoupledTo(plan.PowerCutEnd) != null || loco.EnumerateCoupled().Contains(plan.NearCar))
                {
                    ModEntry.Log?.Warning($"Runaround: {loco.DisplayName} did not finish uncoupling from {plan.NearCar.DisplayName}.");
                    Toast.Present($"{loco.DisplayName}: could not uncouple from the train.");
                    yield break;
                }

                UpdateCars(loco);

                // Call SetOrdersValue directly so waypoint-queue mods do not intercept the order.
                var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
                ae.SetOrdersValue(AutoEngineerMode.Waypoint, plan.AwayForward, plan.SpeedMph, null, plan.Waypoint);

                yield return new WaitForSecondsRealtime(0.5f);

                var wait = new WaitForSecondsRealtime(PollIntervalSeconds);
                float? waypointClearedAt = null;

                while (true)
                {
                    if (loco == null || loco.IsInBardo || farCar == null || farCar.IsInBardo)
                        yield break;

                    if (loco.EnumerateCoupled().Contains(farCar))
                    {
                        // Give the coupling a brief moment to settle, then connect air and release handbrakes.
                        yield return new WaitForSecondsRealtime(0.25f);
                        if (loco == null || loco.IsInBardo)
                            yield break;
                        FinishCoupledConsist(loco);
                        ModEntry.Log?.Info($"Runaround: {loco.DisplayName} coupled to {farCar.DisplayName}; air connected and handbrakes released.");
                        Toast.Present($"{loco.DisplayName}: runaround complete.");
                        yield break;
                    }

                    ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
                    if (ae.Mode != AutoEngineerMode.Waypoint)
                    {
                        ModEntry.Log?.Info($"Runaround: cancelled for {loco.DisplayName} (Auto Engineer mode changed).");
                        yield break;
                    }

                    if (ae.Orders.Waypoint.HasValue)
                    {
                        waypointClearedAt = null;
                        if (ae.Orders.Waypoint.Value.CoupleToCarId != farCar.id)
                        {
                            ModEntry.Log?.Info($"Runaround: cancelled for {loco.DisplayName} (waypoint changed).");
                            yield break;
                        }
                    }
                    else
                    {
                        // Allow a short grace window in case AE cleared the waypoint right as coupling occurred.
                        if (!waypointClearedAt.HasValue)
                            waypointClearedAt = Time.realtimeSinceStartup;
                        else if (Time.realtimeSinceStartup - waypointClearedAt.Value >= WaypointClearGraceSeconds)
                        {
                            ModEntry.Log?.Info($"Runaround: ended for {loco.DisplayName} (waypoint cleared before coupling).");
                            yield break;
                        }
                    }

                    yield return wait;
                }
            }
            finally
            {
                if (_active.TryGetValue(locoId, out (int id, Coroutine routine) current) && current.id == runId)
                    _active.Remove(locoId);
            }
        }

        private static void FinishCoupledConsist(BaseLocomotive loco)
        {
            List<Car> train = loco.EnumerateCoupled().ToList();
            foreach (Car car in train)
            {
                ConnectAir(car);
                if (!RunaroundPlanner.IsPower(car) && car.air.handbrakeApplied)
                    car.SetHandbrake(false);
            }
            UpdateCars(loco);
        }

        private static void ConnectAir(Car car)
        {
            foreach (Car.LogicalEnd end in new[] { Car.LogicalEnd.A, Car.LogicalEnd.B })
            {
                Car neighbor = car.CoupledTo(end);
                if (neighbor != null)
                {
                    Car.LogicalEnd neighborEnd = neighbor.CoupledTo(Car.LogicalEnd.A) == car
                        ? Car.LogicalEnd.A
                        : Car.LogicalEnd.B;
                    if (car.set == neighbor.set && (!car[end].IsAirConnected || !neighbor[neighborEnd].IsAirConnected))
                        StateManager.ApplyLocal(new SetGladhandsConnected(car.id, neighbor.id, true));
                    car.ApplyEndGearChange(end, Car.EndGearStateKey.Anglecock, 1f);
                    neighbor.ApplyEndGearChange(neighborEnd, Car.EndGearStateKey.Anglecock, 1f);
                }
                else
                {
                    car.ApplyEndGearChange(end, Car.EndGearStateKey.Anglecock, 0f);
                }
            }
        }

        private static void UpdateCars(BaseLocomotive loco)
        {
            if (UpdateCarsMethod != null && loco?.AutoEngineerPlanner != null)
                UpdateCarsMethod.Invoke(loco.AutoEngineerPlanner, new object[1]);
        }
    }
}
