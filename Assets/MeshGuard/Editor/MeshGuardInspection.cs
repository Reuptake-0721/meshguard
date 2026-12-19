using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MoJianGuan
{
    public enum AssetUse { Display, Clickable }

    [Serializable]
    public sealed class Inspection
    {
        public string assetPath;
        public string dependencyHash;
        public AssetUse use;
        public int triangleBudget;
        public long triangles;
        public int meshCount;
        public int missingOrBrokenMaterialSlots;
        public int solidColliderCount;
        public int rayHits;
        public int rayCount;
        public bool supportsBoxRepair;
        public bool checksComplete;
        public string[] findings;
        public bool HasBlockingIssue => triangles > triangleBudget || missingOrBrokenMaterialSlots > 0;
        public bool Passes => checksComplete && !HasBlockingIssue &&
            (use == AssetUse.Display || use == AssetUse.Clickable && rayCount == 3 && rayHits == rayCount);
    }

    public static class MeshGuardInspection
    {
        public static Inspection Inspect(string assetPath, AssetUse use, int budget)
        {
            ValidateRequest(use, budget);
            var source = LoadStaticAsset(assetPath);
            return InPreview(source, instance => Analyze(instance, assetPath, use, budget));
        }

        internal static void ValidateRequest(AssetUse use, int budget)
        {
            if (budget < 1 || budget > 10000000)
                throw new ArgumentOutOfRangeException(nameof(budget), "面数预算应为 1 到 10,000,000。");
            if (use != AssetUse.Display && use != AssetUse.Clickable)
                throw new ArgumentException("请选择展示或可点击用途。", nameof(use));

        }

        internal static void ValidatePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                path.Contains("\\") || path.Split('/').Any(p => p == ".." || p == "."))
                throw new ArgumentException("请选择当前 Unity 工程 Assets 里的模型或 Prefab。");
        }

        internal static GameObject LoadStaticAsset(string path)
        {
            ValidatePath(path);
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (asset == null || !EditorUtility.IsPersistent(asset) ||
                PrefabUtility.GetPrefabAssetType(asset) == PrefabAssetType.NotAPrefab)
                throw new ArgumentException("请选择 Project 面板中的静态模型或 Prefab。");

            foreach (var component in asset.GetComponentsInChildren<Component>(true))
                if (!(component is Transform || component is MeshFilter || component is MeshRenderer ||
                      component is BoxCollider || component is SphereCollider || component is CapsuleCollider ||
                      component is MeshCollider))
                    throw new ArgumentException("本版仅检查不含脚本、骨骼或其他组件的静态道具。");
            return asset;
        }

        internal static T InPreview<T>(GameObject source, Func<GameObject, T> action)
        {
            Scene preview = EditorSceneManager.NewPreviewScene();
            try
            {
                var instance = PrefabUtility.InstantiatePrefab(source, preview) as GameObject;
                if (instance == null) throw new InvalidOperationException("无法在预览场景加载资产。");
                return action(instance);
            }
            finally { EditorSceneManager.ClosePreviewScene(preview); }
        }

        internal static Inspection Analyze(GameObject instance, string path, AssetUse use, int budget)
        {
            var report = new Inspection
            {
                assetPath = path, use = use, triangleBudget = budget,
                dependencyHash = AssetDatabase.GetAssetDependencyHash(path).ToString()
            };
            Analyze(instance, report, null);
            return report;
        }

        internal static void Analyze(GameObject instance, Inspection report, MeshGuardToolRunner tools)
        {
            var findings = new List<string>();
            // Never count a subset as the complete asset. A broken sibling also invalidates box repair.
            if (!Check(tools, MeshGuardTool.MeshReferences, () => GetCheckedMeshes(instance),
                items => $"已核对 {items.Length} 个静态网格节点。", out MeshFilter[] filters))
            {
                const string reason = "网格引用未核实，无法检查完整模型。";
                tools.Plan(MeshGuardTool.Triangles, true, reason);
                tools.Plan(MeshGuardTool.Materials, true, reason);
                if (report.use == AssetUse.Clickable) tools.Plan(MeshGuardTool.Rays, true, reason);
                return;
            }
            report.meshCount = filters.Length;
            bool counted = Check(tools, MeshGuardTool.Triangles, () => CountTriangles(filters),
                stats => $"{stats.total:N0} 面，预算 {report.triangleBudget:N0}。"
                    + (stats.total > report.triangleBudget ? "超过预算。" : "符合预算。"),
                out (long total, long largest, string node) counts);
            if (counted)
            {
                report.triangles = counts.total;
                if (counts.total > report.triangleBudget)
                    findings.Add($"三角面数 {counts.total} 超过本次预算 {report.triangleBudget}。" +
                        $"面数最多的节点为 {counts.node}（{counts.largest} 面）。");
            }
            bool materialsChecked = Check(tools, MeshGuardTool.Materials, () => FindBrokenMaterials(filters),
                issues => issues.Count == 0 ? "材质槽关联完整。" : $"发现 {issues.Count} 个未正确关联的材质槽。",
                out List<string> materialIssues);
            if (materialsChecked)
            {
                report.missingOrBrokenMaterialSlots = materialIssues.Count;
                findings.AddRange(materialIssues);
            }
            if (report.use == AssetUse.Clickable)
            {
                if (Check(tools, MeshGuardTool.Rays, () => ProbeClickable(instance, filters),
                    result => $"命中 {result.hits}/3，有效碰撞体 {result.colliderCount} 个。",
                    out (int hits, int colliderCount, bool supportsBoxRepair, string missed) result))
                {
                    report.rayCount = 3;
                    report.rayHits = result.hits;
                    report.solidColliderCount = result.colliderCount;
                    report.supportsBoxRepair = result.supportsBoxRepair;
                    if (report.rayHits != report.rayCount)
                    {
                        findings.Add($"点击射线命中 {report.rayHits}/{report.rayCount}。未命中方向（模型局部坐标）为 {result.missed}。");
                        if (result.colliderCount == 0) findings.Add("未检测到启用的非触发碰撞体。");
                        if (!report.supportsBoxRepair) findings.Add("当前形状或碰撞体配置需要人工确认。");
                    }
                }
            }
            else report.solidColliderCount = ActiveColliders(instance).Length;
            report.checksComplete = counted && materialsChecked && (report.use == AssetUse.Display || report.rayCount == 3);
            report.findings = findings.ToArray();
        }

        private static bool Check<T>(MeshGuardToolRunner tools, MeshGuardTool step, Func<T> action,
            Func<T, string> describe, out T value)
        {
            if (tools != null) return tools.TryRun(step, action, describe, out value);
            value = action();
            return true;
        }

        private static string NodePath(Transform node)
        {
            var parts = new Stack<string>();
            while (node != null)
            {
                parts.Push(node.parent == null ? node.name : $"{node.name}[{node.GetSiblingIndex() + 1}]");
                node = node.parent;
            }
            return string.Join("/", parts);
        }

        private static MeshFilter[] GetCheckedMeshes(GameObject instance)
        {
            var filters = instance.GetComponentsInChildren<MeshFilter>(true);
            var problems = new List<string>();
            foreach (var filter in filters)
            {
                var mesh = filter.sharedMesh;
                if (mesh == null) problems.Add(NodePath(filter.transform) + " 的 MeshFilter 缺少网格引用。");
                else if (mesh.vertexCount == 0 || mesh.subMeshCount == 0)
                    problems.Add(NodePath(filter.transform) + " 的网格为空。");
            }
            foreach (var renderer in instance.GetComponentsInChildren<MeshRenderer>(true))
                if (renderer.GetComponent<MeshFilter>() == null)
                    problems.Add(NodePath(renderer.transform) + " 有 MeshRenderer，但缺少 MeshFilter。");
            if (problems.Count != 0) throw new ArgumentException(string.Join("\n", problems));
            if (filters.Length == 0) throw new ArgumentException("资产中没有可检查的静态网格。");
            return filters;
        }

        private static (long total, long largest, string node) CountTriangles(MeshFilter[] filters)
        {
            long count = 0, largest = 0;
            Transform heaviest = null;
            foreach (var filter in filters)
            {
                var mesh = filter.sharedMesh;
                long local = 0;
                for (int i = 0; i < mesh.subMeshCount; i++)
                {
                    if (mesh.GetTopology(i) != MeshTopology.Triangles)
                        throw new ArgumentException($"{NodePath(filter.transform)} 的子网格 {i + 1} 不是三角网格。");
                    local += mesh.GetIndexCount(i) / 3;
                }
                if (local == 0) throw new ArgumentException(NodePath(filter.transform) + " 没有三角面。");
                count += local;
                if (local > largest)
                {
                    largest = local;
                    heaviest = filter.transform;
                }
            }
            return (count, largest, NodePath(heaviest));
        }

        private static List<string> FindBrokenMaterials(MeshFilter[] filters)
        {
            if (filters.Length == 0) throw new ArgumentException("没有网格可供检查材质槽。");
            var issues = new List<string>();
            foreach (var filter in filters)
            {
                var mesh = filter.sharedMesh;
                var renderer = filter.GetComponent<MeshRenderer>();
                var materials = renderer == null ? Array.Empty<Material>() : renderer.sharedMaterials;
                for (int i = 0; i < mesh.subMeshCount; i++)
                {
                    var material = i < materials.Length ? materials[i] : null;
                    string reason = renderer == null ? "缺少 MeshRenderer" :
                        i >= materials.Length ? "没有对应的材质槽" :
                        material == null ? "未指定材质" :
                        material.shader == null ? "缺少着色器" :
                        material.shader.name == "Hidden/InternalErrorShader" ? "使用了错误着色器" : null;
                    if (reason != null) issues.Add($"{NodePath(filter.transform)} · 材质槽 {i + 1} · {reason}。");
                }
            }
            return issues;
        }

        private static Collider[] ActiveColliders(GameObject instance) =>
            instance.GetComponentsInChildren<Collider>(true)
                .Where(c => c.enabled && !c.isTrigger && c.gameObject.activeInHierarchy).ToArray();

        private static (int hits, int colliderCount, bool supportsBoxRepair, string missed) ProbeClickable(
            GameObject instance, MeshFilter[] filters)
        {
            if (filters.Length == 0) throw new ArgumentException("没有网格可供确定点击位置。");
            var colliders = ActiveColliders(instance);
            Bounds bounds = LocalBounds(instance.transform, filters);
            var missed = ProbeMisses(instance.transform, bounds, colliders);
            bool supportsBoxRepair = instance.activeInHierarchy && filters.Length == 1 &&
                filters[0].gameObject.activeInHierarchy &&
                instance.GetComponentsInChildren<Collider>(true).Length == 0 &&
                IsClosedBox(instance.transform, filters[0], bounds);
            return (3 - missed.Count, colliders.Length, supportsBoxRepair, string.Join("、", missed));
        }

        internal static Bounds LocalBounds(Transform root, MeshFilter[] filters)
        {
            var result = new Bounds();
            bool first = true;
            foreach (var filter in filters)
            {
                var box = filter.sharedMesh.bounds;
                for (int corner = 0; corner < 8; corner++)
                {
                    var local = box.center + Vector3.Scale(box.extents,
                        new Vector3((corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1));
                    var point = root.InverseTransformPoint(filter.transform.TransformPoint(local));
                    if (first) { result = new Bounds(point, Vector3.zero); first = false; }
                    else result.Encapsulate(point);
                }
            }
            return result;
        }

        private static List<string> ProbeMisses(Transform root, Bounds bounds, Collider[] colliders)
        {
            if (colliders.Length != 0) Physics.SyncTransforms();
            var center = root.TransformPoint(bounds.center);
            var missed = new List<string>();
            for (int axis = 0; axis < 3; axis++)
            {
                var originLocal = bounds.center;
                originLocal[axis] -= bounds.extents[axis] + Mathf.Max(0.01f, bounds.size.magnitude * 0.1f);
                var origin = root.TransformPoint(originLocal);
                var direction = center - origin;
                if (direction.sqrMagnitude > 1e-10f)
                {
                    var ray = new Ray(origin, direction.normalized);
                    if (colliders.Any(c => c.Raycast(ray, out _, direction.magnitude * 2.1f))) continue;
                }
                missed.Add("+" + "XYZ"[axis]);
            }
            return missed;
        }

        // A repairable mesh has exactly two complementary corner triangles per outer face.
        // MeshUtility can read imported meshes even when runtime Read/Write is disabled.
        private static bool IsClosedBox(Transform root, MeshFilter filter, Bounds bounds)
        {
            var mesh = filter.sharedMesh;
            var size = bounds.size;
            if (size.x < 0.001f || size.y < 0.001f || size.z < 0.001f || mesh.vertexCount > 4096 ||
                Enumerable.Range(0, mesh.subMeshCount).Sum(i => (long)mesh.GetIndexCount(i)) != 36)
                return false;
            var faceCorners = new int[6];
            var transform = root.worldToLocalMatrix * filter.transform.localToWorldMatrix;
            using (var data = MeshUtility.AcquireReadOnlyMeshData(mesh))
            using (var vertices = new NativeArray<Vector3>(mesh.vertexCount, Allocator.Temp))
            {
                data[0].GetVertices(vertices);
                for (int sub = 0; sub < mesh.subMeshCount; sub++)
                {
                    int length = (int)mesh.GetIndexCount(sub);
                    using (var indices = new NativeArray<int>(length, Allocator.Temp))
                    {
                        data[0].GetIndices(indices, sub, true);
                        for (int i = 0; i + 2 < length; i += 3)
                        {
                            Vector3 a = transform.MultiplyPoint3x4(vertices[indices[i]]);
                            Vector3 b = transform.MultiplyPoint3x4(vertices[indices[i + 1]]);
                            Vector3 c = transform.MultiplyPoint3x4(vertices[indices[i + 2]]);
                            int face = FindFace(a, b, c, bounds);
                            if (face < 0) return false;
                            int u = (face / 2 + 1) % 3;
                            int v = (face / 2 + 2) % 3;
                            int corners = CornerBit(a, u, v, bounds) | CornerBit(b, u, v, bounds) |
                                CornerBit(c, u, v, bounds);
                            if (corners != 7 && corners != 11 && corners != 13 && corners != 14)
                                return false;
                            int missing = 15 ^ corners;
                            if ((faceCorners[face] & missing) != 0) return false;
                            faceCorners[face] |= missing;
                        }
                    }
                }
            }
            // Missing corners 0 and 3, or 1 and 2, leave the shared edge on a diagonal.
            return faceCorners.All(corners => corners == 9 || corners == 6);
        }

        private static int CornerBit(Vector3 point, int u, int v, Bounds bounds)
        {
            int x = End(point[u], u, bounds);
            int y = End(point[v], v, bounds);
            return x < 0 || y < 0 ? 16 : 1 << (x + 2 * y);
        }

        private static int End(float value, int axis, Bounds bounds)
        {
            float tolerance = Mathf.Max(0.00001f, bounds.size[axis] * 0.0005f);
            if (Mathf.Abs(value - bounds.min[axis]) <= tolerance) return 0;
            if (Mathf.Abs(value - bounds.max[axis]) <= tolerance) return 1;
            return -1;
        }

        private static int FindFace(Vector3 a, Vector3 b, Vector3 c, Bounds bounds)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                int end = End(a[axis], axis, bounds);
                if (end >= 0 && End(b[axis], axis, bounds) == end && End(c[axis], axis, bounds) == end)
                    return axis * 2 + end;
            }
            return -1;
        }
    }
}
