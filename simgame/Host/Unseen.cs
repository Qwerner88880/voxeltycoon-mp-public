using System;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Meshers;

namespace SimGame;

// То, что игра считает только для глаз: здесь смотреть некому, а времени и памяти это брало больше самих правил
internal static class Unseen
{
    public static void Skip(Harmony harmony, HarmonyMethod skip)
    {
        var faces = AccessTools.DeclaredMethod(typeof(QuickMesher), "MeshFace");
        harmony.Patch(faces, prefix: new HarmonyMethod(typeof(Unseen), nameof(Face)));
#if !GAME_089
        harmony.Patch(AccessTools.DeclaredMethod(typeof(QuickMesher), "FillSurface"), prefix: new HarmonyMethod(typeof(Unseen), nameof(Surface)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ChunkRenderer), "ApplyMeshData"), prefix: new HarmonyMethod(typeof(Unseen), nameof(Apply)));
#endif
        // что под указателем мыши: подсказка и подсветка. Мыши здесь нет
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VoxelTycoon.Game.GameUI), "GenerateCursorEvents"), prefix: skip);
        var ray = typeof(ObjectRaycaster);
        harmony.Patch(AccessTools.DeclaredMethod(ray, "OnUpdate"), prefix: new HarmonyMethod(typeof(Unseen), nameof(Later)));
        harmony.Patch(AccessTools.DeclaredMethod(ray, "GetInternal"), prefix: new HarmonyMethod(typeof(Unseen), nameof(Now)));
        // места значков над постройками на экране, их порядок и цвет неба
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Company).Assembly.GetType("VoxelTycoon.UI.IndicatorManager", true), "OnLateUpdate"), prefix: skip);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Company).Assembly.GetType("VoxelTycoon.Rendering.GradientSkyboxHelper", true), "LerpSkybox"), prefix: skip);
        foreach (string name in new[] { "VoxelTycoon.Tracks.Rails.TrainAudio", "VoxelTycoon.Tracks.Roads.CarAudio" })
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Company).Assembly.GetType(name, true), "OnUpdate"), prefix: skip);
        }
    }

#if GAME_089
    // В игре 0.89 земля и вода рисуются за один проход, поэтому сетка считается сразу; дешевле только каждая грань
    private static bool Face(ref Voxel voxel, int x, int y, int z, VoxelFace face, float height, MeshData ____landMeshData, MeshData ____waterMeshData)
    {
        if ((voxel.Transparency & face) != face) Draw(voxel.IsLiquid ? ____waterMeshData : ____landMeshData, x, y, z, face, height);
        return false;
    }
#else
    // Сетку земли читают только лучи да касания, и то в немногих местах, а кусков земли тысячи. Поэтому кусок запоминает, где он,
    // и считается, когда до него дотронулись. Вода и лава считаются сразу: по тому, есть ли они, игра решает, что показать
    private static (Xz Min, Xz Max)? _land;
    private static bool _now;
    private static readonly MeshData Land = new(), Water = new(), Lava = new();

    private static bool Surface(Xz ____min, Xz ____max, Xz ____heightsMin, int[] ____groundHeights, Voxel[] ____voxelCache, bool ____meshingGround, int ____fillMode, MeshData ____landMeshData)
    {
        if (!____meshingGround || ____fillMode != 0 || _now) return true;
        _land = null;
        int lava = WorldSettings.Current.LavaHeight;
        bool any = false;
        for (int x = ____min.X - 1; x <= ____max.X + 1; x++)
        {
            for (int z = ____min.Z - 1; z <= ____max.Z + 1; z++)
            {
                int cell = x - ____heightsMin.X + (z - ____heightsMin.Z) * 14, height = ____groundHeights[cell];
                // край мира, глубокая яма с лавой рядом или высота вне запомненных — обычным ходом
                if (height < -32 || height > 31 || height <= lava + 1) return true;
                any |= x >= ____min.X && x <= ____max.X && z >= ____min.Z && z <= ____max.Z && ____voxelCache[cell + (height + 32) * 14 * 14] is { IsLiquid: false } top && (top.Transparency & VoxelFace.Up) == 0;
            }
        }
        if (!any) return true;
        _land = (____min, ____max);
        // игре важно лишь, что точки есть
        ____landMeshData.Vertices.Add(default);
        return false;
    }

    private static bool Apply(MeshData meshData, Mesh ____mesh, MeshCollider ____meshCollider)
    {
        if (_land is not { } land || ____meshCollider is null) return true;
        _land = null;
        var ground = new Bounds();
        ground.SetMinMax(new Vector3(land.Min.X, -1000f, land.Min.Z), new Vector3(land.Max.X + 1f, 1000f, land.Max.Z + 1f));
        Engine.MeshBody.Put(____mesh, ground, () => Fill(____mesh, land.Min, land.Max));
        ____meshCollider.sharedMesh = ____mesh;
        return false;
    }

    private static void Fill(Mesh mesh, Xz min, Xz max)
    {
        _now = true;
        try
        {
            Manager<WorldManager>.Current.Mesher.Fill(min, max, Land, Water, Lava);
            Land.Apply(mesh);
        }
        finally
        {
            _now = false;
        }
    }

    private static bool Face(ref Voxel voxel, int x, int y, int z, VoxelFace face, float height, int ____fillMode, bool ____meshingGround, MeshData ____landMeshData, MeshData ____waterMeshData, MeshData ____lavaMeshData)
    {
        // остальные режимы перерисовывают одну воду
        if (____fillMode != 0) return true;
        bool water = voxel.IsLiquid && y > WorldSettings.Current.LavaHeight;
        if (____meshingGround == water || (voxel.Transparency & face) == face) return false;
        Draw(water ? ____waterMeshData : voxel.IsLiquid ? ____lavaMeshData : ____landMeshData, x, y, z, face, height);
        return false;
    }
#endif

    // Грань земли: те же четыре точки и два треугольника, по которым идут лучи и касания, но без теней, цвета и блеска снега
    private static void Draw(MeshData data, int x, int y, int z, VoxelFace face, float height)
    {
        Vector3 corner, along, down;
        switch (face)
        {
            case VoxelFace.Up:
                corner = new Vector3(x, y + height, z);
                along = new Vector3(0f, 0f, 1f);
                down = new Vector3(1f, 0f, 0f);
                break;
            case VoxelFace.Forward:
                corner = new Vector3(x + 1f, y + height, z + 1f);
                along = new Vector3(-1f, 0f, 0f);
                down = new Vector3(0f, -height, 0f);
                break;
            case VoxelFace.Right:
                corner = new Vector3(x + 1f, y + height, z);
                along = new Vector3(0f, 0f, 1f);
                down = new Vector3(0f, -height, 0f);
                break;
            case VoxelFace.Back:
                corner = new Vector3(x, y + height, z);
                along = new Vector3(1f, 0f, 0f);
                down = new Vector3(0f, -height, 0f);
                break;
            case VoxelFace.Left:
                corner = new Vector3(x, y + height, z + 1f);
                along = new Vector3(0f, 0f, -1f);
                down = new Vector3(0f, -height, 0f);
                break;
            default:
                return;
        }
        var points = data.Vertices;
        var corners = data.Triangles;
        int first = points.Count;
        points.Add(corner);
        points.Add(corner + along);
        points.Add(corner + along + down);
        points.Add(corner + down);
        corners.Add(first);
        corners.Add(first + 1);
        corners.Add(first + 2);
        corners.Add(first);
        corners.Add(first + 2);
        corners.Add(first + 3);
    }

    // Что под указателем мыши, игра узнаёт каждый кадр лучом через весь мир. Запоминаем луч, а пускаем, только если спросили
    private static Ray? _ray;

    private static bool Later()
    {
#if GAME_089
        _ray = CameraController.Current.Camera.ScreenPointToRay(Input.mousePosition);
#else
        _ray = CameraController.Current.ScreenPointToRay(Input.mousePosition);
#endif
        return false;
    }

    private static void Now(RaycastHit[] ____raycastHits, ref int ____hitsCount)
    {
        if (_ray is not { } ray) return;
        _ray = null;
        ____hitsCount = Physics.RaycastNonAlloc(ray, ____raycastHits, 500f);
    }
}
