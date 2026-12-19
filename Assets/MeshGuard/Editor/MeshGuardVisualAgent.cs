using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityMeshSimplifier;
using Object = UnityEngine.Object;

namespace MoJianGuan
{
    [Serializable]
    internal sealed class VisualAttempt
    {
        public string profile, status, comparison;
        public int triangles, worstView;
        public float requestedQuality, minSsim, minIou;
        public VisualScore[] views;
    }

    [Serializable]
    internal sealed class VisualReport
    {
        public string source, dependencyHash, status, outputPrefab, outputMesh, folder;
        public string unityVersion, graphicsApi;
        public int imageSize;
        public int sourceTriangles, budget;
        public float minSsim, minIou;
        public VisualAttempt[] attempts;
        public VisualAttempt verified;
    }

    internal static class MeshGuardVisualAgent
    {
        internal const float DefaultSsim = 0.93f;
        internal const float DefaultIou = 0.97f;
        internal const string EvidenceRoot = "MeshGuardReports";

        internal static VisualReport Diagnose(string path)
        {
            var source = MeshGuardInspection.LoadStaticAsset(path);
            var report = NewReport(path);
            return MeshGuardInspection.InPreview(source, instance =>
            {
                var frames = MeshGuardCapture.Capture(instance, MeshGuardCapture.GetBounds(instance),
                    MeshGuardCapture.ViewCount, true);
                foreach (var frame in frames) MeshGuardVisualDiff.RequireVisible(frame);
                WriteBaseline(report, frames);
                report.status = "captured";
                return WriteReport(report);
            });
        }

        internal static VisualReport Optimize(string path, int budget, float minSsim, float minIou, bool allowOptimize)
        {
            if (!allowOptimize) throw new InvalidOperationException("未授权减面和生成副本。");
            if (budget < 4 || budget > 250000 || !(minSsim > 0 && minSsim <= 1) || !(minIou > 0 && minIou <= 1))
                throw new ArgumentException("预算应为 4–250,000，两个视觉门槛须大于 0 且不超过 1。");
            var source = MeshGuardInspection.LoadStaticAsset(path);
            var report = NewReport(path);
            report.budget = budget;
            report.minSsim = minSsim;
            report.minIou = minIou;
            var attempts = new List<VisualAttempt>();
            try
            {
                MeshGuardInspection.InPreview(source, instance =>
                {
                    var filter = GetOptimizableMesh(instance);
                    var original = filter.sharedMesh;
                    report.sourceTriangles = Triangles(original);
                    var bounds = MeshGuardCapture.GetBounds(instance);
                    var baseline = MeshGuardCapture.Capture(instance, bounds, MeshGuardCapture.ViewCount, true);
                    foreach (var frame in baseline) MeshGuardVisualDiff.RequireVisible(frame);
                    WriteBaseline(report, baseline);
                    if (report.sourceTriangles <= budget)
                    {
                        report.status = "within_budget";
                        return true;
                    }

                    var readable = original.isReadable ? original : CopyReadable(original);
                    try
                    {
                        float target = (float)budget / report.sourceTriangles;
                        if (!TryProfile("较激进减面", Mathf.Max(4f / report.sourceTriangles, target * 0.22f), false) &&
                            !TryProfile("保留曲率与边界", target, true))
                            TryProfile("预算内常规减面", target, false);

                        bool TryProfile(string profile, float quality, bool protect)
                        {
                            var attempt = new VisualAttempt { profile = profile, requestedQuality = quality };
                            attempts.Add(attempt);
                            var candidate = Simplify(readable, quality, protect);
                            try
                            {
                                attempt.triangles = Triangles(candidate);
                                if (attempt.triangles < 4 || attempt.triangles >= report.sourceTriangles ||
                                    attempt.triangles > budget || candidate.subMeshCount != original.subMeshCount)
                                {
                                    attempt.status = "rejected_budget_or_mesh";
                                    return false;
                                }
                                filter.sharedMesh = candidate;
                                Evaluate(report, attempt, baseline, instance, bounds, $"候选{attempts.Count}");
                                if (attempt.status != "passed") return false;
                                SaveAndVerify(report, source, instance, filter, candidate, baseline, bounds);
                                return true;
                            }
                            finally
                            {
                                filter.sharedMesh = original;
                                if (!EditorUtility.IsPersistent(candidate)) Object.DestroyImmediate(candidate);
                            }
                        }
                    }
                    finally
                    {
                        if (readable != original) Object.DestroyImmediate(readable);
                    }
                    return true;
                });
                if (string.IsNullOrEmpty(report.status)) report.status = "held";
                report.attempts = attempts.ToArray();
                return WriteReport(report);
            }
            catch
            {
                if (!string.IsNullOrEmpty(report.outputPrefab)) AssetDatabase.DeleteAsset(report.outputPrefab);
                if (!string.IsNullOrEmpty(report.outputMesh)) AssetDatabase.DeleteAsset(report.outputMesh);
                throw;
            }
        }

        private static MeshFilter GetOptimizableMesh(GameObject instance)
        {
            var filters = instance.GetComponentsInChildren<MeshFilter>(true);
            var renderers = instance.GetComponentsInChildren<MeshRenderer>(true);
            if (filters.Length != 1 || renderers.Length != 1 || renderers[0].gameObject != filters[0].gameObject ||
                !renderers[0].enabled || !filters[0].gameObject.activeInHierarchy || filters[0].sharedMesh == null ||
                instance.GetComponentInChildren<MeshCollider>(true) != null)
                throw new ArgumentException("自动减面需要单网格静态道具，且道具不能带网格碰撞体。");
            var mesh = filters[0].sharedMesh;
            if (mesh.blendShapeCount > 0 || mesh.bindposeCount > 0 ||
                !mesh.HasVertexAttribute(VertexAttribute.Normal) || Triangles(mesh) > 250000)
                throw new ArgumentException("当前减面入口支持有法线、25 万三角面以内的静态网格。");
            var materials = renderers[0].sharedMaterials;
            if (materials.Length != mesh.subMeshCount || materials.Any(material => material == null ||
                material.shader == null || !material.shader.isSupported || material.shader.name == "Hidden/InternalErrorShader" ||
                material.GetTag("RenderType", true, "") != "Opaque"))
                throw new ArgumentException("自动减面需要每个子网格都关联有效的不透明材质。");
            return filters[0];
        }

        private static int Triangles(Mesh mesh)
        {
            int triangles = 0;
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                if (mesh.GetTopology(i) != MeshTopology.Triangles)
                    throw new ArgumentException("自动减面需要三角网格。");
                triangles += (int)mesh.GetIndexCount(i) / 3;
            }
            return triangles;
        }

        private static Mesh CopyReadable(Mesh source)
        {
            using (var input = MeshUtility.AcquireReadOnlyMeshData(source))
            {
                var output = Mesh.AllocateWritableMeshData(1);
                var mesh = new Mesh { name = source.name };
                bool applied = false;
                try
                {
                    var read = input[0];
                    var write = output[0];
                    write.SetVertexBufferParams(read.vertexCount, source.GetVertexAttributes());
                    for (int stream = 0; stream < read.vertexBufferCount; stream++)
                        NativeArray<byte>.Copy(read.GetVertexData<byte>(stream), write.GetVertexData<byte>(stream));
                    var indices = read.GetIndexData<byte>();
                    write.SetIndexBufferParams(indices.Length / (read.indexFormat == IndexFormat.UInt16 ? 2 : 4),
                        read.indexFormat);
                    NativeArray<byte>.Copy(indices, write.GetIndexData<byte>());
                    write.subMeshCount = read.subMeshCount;
                    for (int i = 0; i < read.subMeshCount; i++)
                        write.SetSubMesh(i, read.GetSubMesh(i), MeshUpdateFlags.DontRecalculateBounds);
                    Mesh.ApplyAndDisposeWritableMeshData(output, mesh, MeshUpdateFlags.DontRecalculateBounds);
                    applied = true;
                    mesh.bounds = source.bounds;
                    return mesh;
                }
                catch { Object.DestroyImmediate(mesh); throw; }
                finally { if (!applied) output.Dispose(); }
            }
        }

        private static Mesh Simplify(Mesh source, float quality, bool protect)
        {
            var options = SimplificationOptions.Default;
            options.PreserveBorderEdges = protect;
            options.PreserveUVSeamEdges = protect;
            options.PreserveUVFoldoverEdges = protect;
            options.PreserveSurfaceCurvature = protect;
            var simplifier = new MeshSimplifier { SimplificationOptions = options };
            simplifier.Initialize(source);
            simplifier.SimplifyMesh(quality);
            var mesh = simplifier.ToMesh();
            mesh.name = source.name + "_视觉减面";
            mesh.RecalculateBounds();
            return mesh;
        }

        private static void Evaluate(VisualReport report, VisualAttempt attempt, VisualFrame[] baseline,
            GameObject candidate, Bounds bounds, string label)
        {
            var frames = MeshGuardCapture.Capture(candidate, bounds, baseline.Length, true);
            attempt.views = frames.Select((frame, i) => MeshGuardVisualDiff.Compare(baseline[i], frame, i)).ToArray();
            attempt.minSsim = attempt.views.Min(view => view.rgbSsim);
            attempt.minIou = attempt.views.Min(view => view.silhouetteIou);
            attempt.status = attempt.minSsim >= report.minSsim && attempt.minIou >= report.minIou
                ? "passed" : "rejected_visual";
            var worst = attempt.views.OrderBy(view =>
                Mathf.Min(view.rgbSsim / report.minSsim, view.silhouetteIou / report.minIou)).First();
            attempt.worstView = worst.view;
            attempt.comparison = label + "_对比.png";
            MeshGuardVisualDiff.WriteComparison(Path.Combine(report.folder, attempt.comparison),
                baseline[worst.view - 1], frames[worst.view - 1]);
        }

        private static void SaveAndVerify(VisualReport report, GameObject source, GameObject instance,
            MeshFilter filter, Mesh candidate, VisualFrame[] baseline, Bounds bounds)
        {
            if (AssetDatabase.GetAssetDependencyHash(report.source).ToString() != report.dependencyHash)
                throw new InvalidOperationException("源资产已发生变化，请重新运行。");
            var folder = MeshGuardAgent.OutputFolder;
            if (!AssetDatabase.IsValidFolder(folder)) AssetDatabase.CreateFolder("Assets", "MeshGuardOutput");
            var meshPath = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{source.name}_视觉减面.asset");
            var prefabPath = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{source.name}_视觉减面.prefab");
            AssetDatabase.CreateAsset(candidate, meshPath);
            report.outputMesh = meshPath;
            filter.sharedMesh = AssetDatabase.LoadAssetAtPath<Mesh>(meshPath);
            PrefabUtility.SaveAsPrefabAsset(instance, prefabPath, out bool saved);
            if (!saved) throw new InvalidOperationException("Unity 无法保存减面副本。");
            report.outputPrefab = prefabPath;
            report.verified = MeshGuardInspection.InPreview(MeshGuardInspection.LoadStaticAsset(prefabPath), reloaded =>
            {
                var mesh = GetOptimizableMesh(reloaded).sharedMesh;
                var check = new VisualAttempt { profile = "重新加载副本复验", triangles = Triangles(mesh) };
                Evaluate(report, check, baseline, reloaded, bounds, "复验");
                return check;
            });
            if (report.verified.status != "passed" || report.verified.triangles > report.budget ||
                AssetDatabase.GetAssetDependencyHash(report.source).ToString() != report.dependencyHash)
                throw new InvalidOperationException("重新加载后未通过复验，已撤回生成的副本。");
            report.status = "released";
        }

        private static VisualReport NewReport(string path)
        {
            string folder = Path.GetFullPath(Path.Combine(EvidenceRoot, DateTime.Now.ToString("yyyyMMdd_HHmmss") +
                "_" + Guid.NewGuid().ToString("N").Substring(0, 8)));
            Directory.CreateDirectory(folder);
            return new VisualReport
            {
                source = path, dependencyHash = AssetDatabase.GetAssetDependencyHash(path).ToString(), folder = folder,
                unityVersion = Application.unityVersion, graphicsApi = SystemInfo.graphicsDeviceType.ToString(),
                imageSize = MeshGuardCapture.Size,
                attempts = Array.Empty<VisualAttempt>()
            };
        }

        private static void WriteBaseline(VisualReport report, VisualFrame[] frames)
        {
            MeshGuardVisualDiff.WriteDiagnostic(Path.Combine(report.folder, "四通道.png"), frames[0]);
            MeshGuardVisualDiff.WriteOrbit(Path.Combine(report.folder, "八视角.png"), frames);
        }

        private static VisualReport WriteReport(VisualReport report)
        {
            File.WriteAllText(Path.Combine(report.folder, "验收.json"), JsonUtility.ToJson(report, true));
            return report;
        }
    }
}
