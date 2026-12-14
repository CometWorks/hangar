using System;
using System.Collections.Generic;
using System.Linq;
using PluginSdk.Clustering;
using Sandbox.Game.Entities;

namespace ServerPlugin;

/// <summary>
/// The grids whose store runs on a worker, game thread only. The grids stay in the world until their
/// entry is written, as a store can fail; this keeps that window safe. A grid is stored by one save at
/// a time. When the store ends, the grids leave the world only if they are still here and unchanged
/// (no new pilot, the same blocks): otherwise the entry goes again and the ship stays where it is. A
/// grid that a cluster handover is moving waits for the move's end: kept here, it leaves the world;
/// moved, its entry goes. A grid the cluster froze for a handover or a drain is on its way into another
/// node's copy or a save, so it can't leave the world here: its store is refused, and one that lands
/// while it is frozen takes its entry back (SE-2466). A node stop in the window keeps the ship in the
/// world, and at worst also in the Hangar.
/// </summary>
internal static class StoresInFlight
{
    // What the grids were at the snapshot
    private sealed class Flight
    {
        public List<MyCubeGrid> Grids;
        public int Blocks;
        public int Pilots;
        public Action<bool> Ended;
        public bool Leaving;
        public bool Automatic;
    }

    private static readonly Dictionary<long, Flight> flights = new Dictionary<long, Flight>();
    private static IDisposable handover;
    private static bool noHandover;
    private static long nextRegistrationTick;

    /// <summary>Takes the grids for a store, or says why not</summary>
    public static bool Take(
        IReadOnlyList<MyCubeGrid> grids,
        out string error,
        bool automatic = false
    )
    {
        if (automatic && !SteadyGroup(grids))
        {
            error = "Automatic storage requires a complete, stationary grid group.";
            return false;
        }
        if (grids.Any(grid => flights.ContainsKey(grid.EntityId)))
        {
            error = "That grid is already being stored.";
            return false;
        }
        if (Frozen(grids))
        {
            error = "That grid is moving between servers, try again in a moment.";
            return false;
        }
        var flight = new Flight
        {
            Automatic = automatic,
            Grids = grids.ToList(),
            Blocks = grids.Sum(grid => grid.BlocksCount),
            Pilots = Pilots(grids),
        };
        foreach (var grid in grids)
            flights[grid.EntityId] = flight;
        error = null;
        return true;
    }

    /// <summary>Gives the grids back after a store that wrote nothing</summary>
    public static void Release(IReadOnlyList<MyCubeGrid> grids)
    {
        foreach (var grid in grids)
            flights.Remove(grid.EntityId);
    }

    /// <summary>
    /// After a store that wrote the entry: closes the grids and calls ended(true), or, when they left or
    /// changed meanwhile, leaves them and calls ended(false), now or once a handover ends.
    /// </summary>
    public static void Land(IReadOnlyList<MyCubeGrid> grids, Action<bool> ended)
    {
        var flight =
            grids.Count > 0 && flights.TryGetValue(grids[0].EntityId, out var found) ? found : null;
        if (flight == null)
        {
            ended(false);
            return;
        }
        flight.Ended = ended;
        if (!flight.Leaving)
            End(flight, moved: false);
    }

    private static void End(Flight flight, bool moved)
    {
        Release(flight.Grids);
        var here =
            !moved
            && flight.Grids.All(grid => !grid.MarkedForClose && !grid.Closed)
            && flight.Grids.Sum(grid => grid.BlocksCount) == flight.Blocks
            && Pilots(flight.Grids) <= flight.Pilots
            && !Frozen(flight.Grids)
            && (!flight.Automatic || SteadyGroup(flight.Grids));
        if (here)
            foreach (var grid in flight.Grids)
                grid.Close();
        flight.Ended(here);
    }

    // A ship can start moving or dock while the worker writes the entry.
    // Compare the actual members, since a replacement head can have the same block count.
    private static bool SteadyGroup(IReadOnlyList<MyCubeGrid> grids)
    {
        // Keep these limits in sync with the cluster plugin's BridgeCleanup.MaxSpeed and MaxSpin.
        const float maxSpeed = 0.1f;
        const float maxSpin = (float)(0.1 * Math.PI / 180);
        if (grids.Count == 0 || MyCubeGridGroups.Static is not { } trees)
            return false;
        var members = new HashSet<MyCubeGrid>(grids);
        var root = grids[0];
        return members.Count == grids.Count
            && members.SetEquals(trees.Logical.GetGroupNodes(root))
            && members.SetEquals(trees.Mechanical.GetGroupNodes(root))
            && members.SetEquals(trees.Physical.GetGroupNodes(root))
            && members.All(g =>
                g.InScene
                && !g.Closed
                && !g.MarkedForClose
                && g.Physics != null
                && g.Physics.LinearVelocity.LengthSquared() <= maxSpeed * maxSpeed
                && g.Physics.AngularVelocity.LengthSquared() <= maxSpin * maxSpin
            );
    }

    // The cluster's frozen mark (ClusterRuntime.IsFrozen), absent outside a cluster
    private static bool Frozen(IEnumerable<MyCubeGrid> grids) =>
        AppDomain.CurrentDomain.GetData("CometWorks.Cluster.IsFrozen") is Func<long, bool> frozen
        && grids.Any(grid => frozen(grid.EntityId));

    private static int Pilots(IEnumerable<MyCubeGrid> grids) =>
        grids.Sum(grid => grid.GetFatBlocks<MyCockpit>().Count(seat => seat.Pilot != null));

    // Game thread: registers the handover hook once the cluster's plugin services exist
    public static void Update(long tick, string pluginId)
    {
        if (
            handover != null
            || noHandover
            || !PluginCluster.IsClusterProcess
            || tick < nextRegistrationTick
        )
            return;

        nextRegistrationTick = tick + 60;
        if (PluginCluster.Current == null)
            return;
        handover = PluginCluster.ForPlugin(pluginId).RegisterGridHandover(new Handover());
        noHandover = handover == null;
    }

    public static void Dispose()
    {
        handover?.Dispose();
        handover = null;
        noHandover = false;
        flights.Clear();
    }

    private sealed class Handover : IPluginGridHandover
    {
        public byte[] Leaving(long gridId)
        {
            if (flights.TryGetValue(gridId, out var flight))
                flight.Leaving = true;
            return null;
        }

        public void Left(long gridId) => Settle(gridId, moved: true);

        public void Stayed(long gridId) => Settle(gridId, moved: false);

        public void Arrived(long gridId, byte[] state) { }

        private static void Settle(long gridId, bool moved)
        {
            if (!flights.TryGetValue(gridId, out var flight) || !flight.Leaving)
                return;
            flight.Leaving = false;
            if (flight.Ended != null)
                End(flight, moved);
            else if (moved)
                // The store is still running: it lands on grids that are gone
                Release(flight.Grids);
        }
    }
}
