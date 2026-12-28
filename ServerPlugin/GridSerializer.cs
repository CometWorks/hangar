using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using SpaceEngineers.Game.ModAPI.Ingame;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;

namespace ServerPlugin;

public static class GridSerializer
{
    // The grids as a blueprint, on the game thread; Write puts it into a file on any thread
    public static MyObjectBuilder_Definitions Snapshot(
        string blueprintName,
        IEnumerable<MyCubeGrid> grids
    )
    {
        var definition =
            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_ShipBlueprintDefinition>();
        definition.Id = new MyDefinitionId(
            new MyObjectBuilderType(typeof(MyObjectBuilder_ShipBlueprintDefinition)),
            blueprintName
        );
        definition.CubeGrids = grids.Select(GetObjectBuilder).ToArray();
        SanitizeStoredProjectorBlueprints(definition.CubeGrids);

        var definitions =
            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Definitions>();
        definitions.ShipBlueprints = new[] { definition };
        return definitions;
    }

    // The blueprint as the bytes of an .sbc file, or null when it doesn't serialize; any thread
    public static byte[] Write(MyObjectBuilder_Definitions definitions)
    {
        using var stream = new MemoryStream();
        return MyObjectBuilderSerializerKeen.SerializeXML(stream, definitions)
            ? stream.ToArray()
            : null;
    }

    // The grids of an .sbc file's bytes; any thread
    public static bool Load(byte[] blob, out List<MyObjectBuilder_CubeGrid> grids)
    {
        grids = new List<MyObjectBuilder_CubeGrid>();
        if (
            !MyObjectBuilderSerializerKeen.DeserializeXML(
                blob,
                out MyObjectBuilder_Definitions definitions,
                out _
            )
        )
            return false;

        if (definitions.ShipBlueprints != null)
        {
            foreach (var blueprint in definitions.ShipBlueprints)
            {
                if (blueprint?.CubeGrids != null)
                    grids.AddRange(blueprint.CubeGrids);
            }
        }

        if (definitions.Prefabs != null)
        {
            foreach (var prefab in definitions.Prefabs)
            {
                if (prefab?.CubeGrids != null)
                    grids.AddRange(prefab.CubeGrids);
            }
        }

        grids.RemoveAll(grid => grid == null);
        SanitizeStoredProjectorBlueprints(grids);

        foreach (var grid in grids)
            ResetLandingGear(grid);

        return grids.Count > 0;
    }

    public static void TransferOwnership(
        IEnumerable<MyObjectBuilder_CubeGrid> grids,
        long identityId
    )
    {
        foreach (var grid in grids)
        {
            foreach (var block in grid.CubeBlocks)
            {
                block.Owner = identityId;
                block.BuiltBy = identityId;
            }
        }
    }

    private static MyObjectBuilder_CubeGrid GetObjectBuilder(MyCubeGrid grid)
    {
        RemovePilots(grid);
        if (grid.GetObjectBuilder() is not MyObjectBuilder_CubeGrid objectBuilder)
            throw new InvalidOperationException(
                $"{grid.DisplayName} did not produce a cube-grid object builder."
            );

        return objectBuilder;
    }

    private static void SanitizeStoredProjectorBlueprints(
        IEnumerable<MyObjectBuilder_CubeGrid> grids
    )
    {
        var visited = new HashSet<MyObjectBuilder_CubeGrid>();
        foreach (var grid in grids)
        {
            if (grid?.CubeBlocks == null)
                continue;

            foreach (var projector in grid.CubeBlocks.OfType<MyObjectBuilder_Projector>())
                SanitizeProjectorBlueprint(projector, visited);
        }
    }

    private static void SanitizeProjectorBlueprint(
        MyObjectBuilder_Projector projector,
        HashSet<MyObjectBuilder_CubeGrid> visited
    )
    {
        if (projector.ProjectedGrids != null)
        {
            projector.ProjectedGrids.RemoveAll(grid => grid == null);
            foreach (var projectedGrid in projector.ProjectedGrids)
                SanitizeProjectedGrid(projectedGrid, visited);
        }

        SanitizeProjectedGrid(projector.ProjectedGrid, visited);
    }

    private static void SanitizeProjectedGrid(
        MyObjectBuilder_CubeGrid projectedGrid,
        HashSet<MyObjectBuilder_CubeGrid> visited
    )
    {
        if (
            projectedGrid == null
            || !visited.Add(projectedGrid)
            || projectedGrid.CubeBlocks == null
        )
            return;

        foreach (var cubeBlock in projectedGrid.CubeBlocks)
        {
            if (cubeBlock == null)
                continue;

            if (cubeBlock.ConstructionStockpile != null)
                cubeBlock.ConstructionStockpile.Items =
                    Array.Empty<MyObjectBuilder_StockpileItem>();

            if (cubeBlock is MyObjectBuilder_Projector nestedProjector)
                SanitizeProjectorBlueprint(nestedProjector, visited);
        }
    }

    private static void RemovePilots(MyCubeGrid grid)
    {
        foreach (var cockpit in grid.GetFatBlocks().OfType<MyCockpit>())
        {
            if (cockpit.Pilot == null)
                continue;

            cockpit.RequestRemovePilot();
            cockpit.RemovePilot();
        }
    }

    // Unlocks the gears: what they held may be gone. AutoLock is the player's setting and stays.
    private static void ResetLandingGear(MyObjectBuilder_CubeGrid grid)
    {
        foreach (var block in grid.CubeBlocks.OfType<MyObjectBuilder_LandingGear>())
        {
            block.IsLocked = false;
            block.FirstLockAttempt = false;
            block.AttachedEntityId = null;
            block.MasterToSlave = null;
            block.GearPivotPosition = null;
            block.OtherPivot = null;
            block.LockMode = LandingGearMode.Unlocked;
        }
    }
}
