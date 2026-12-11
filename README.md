# Runaround

**Download:** [railroadermods.com/mod/runaround](https://railroadermods.com/mod/runaround) (virus-scanned releases), or install and keep it updated with the [Switchyard mod manager](https://github.com/jamesplotts/switchyard).

Mod Catalog: https://jamesplotts.github.io/railroader-mods/#mod=runaround

A Railroader mod (0.6+) that adds a **Runaround** right-click option to the locomotive designation (for example, `D&RGW 101`) in the Selected Locomotive window.

## What it does

Right-click the locomotive's designation in the Selected Locomotive window and choose **Runaround**:

1. **Verifies a clear runaround path first** — checks that the locomotive lash-up can route around the coupled cars and couple onto the opposite end. If no clear path exists (cars on both sides, no passing track, fouled switch, or no room at the far end), it leaves the train coupled and shows a toast explaining why.
2. **Disconnects cleanly** — closes both angle cocks, parts the gladhands, pulls the cut lever, and sets handbrakes on the cut-off cars. Coupled MU or double-headed locomotives and tenders stay together as one unit.
3. **Sets a coupling waypoint to the opposite end** — switches the Auto Engineer to Waypoint mode (preserving the current max speed, or defaulting to 15 mph if 0) and routes the locomotive around the cars to couple onto the far end.
4. **Finishes the consist automatically** — once coupled onto the opposite end, reconnects air hoses, opens the angle cocks, and releases handbrakes on the cars.

## Building

1. Copy `Paths.user.example` to `Paths.user` and set `GameDir` (and optionally `ModDevDir`).
2. Run `dotnet build Runaround/Runaround.csproj` (Debug deploys to `ModDevDir`; Release packages `bin/Runaround_<version>.zip`).
