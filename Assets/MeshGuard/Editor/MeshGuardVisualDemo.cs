using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MoJianGuan
{
    internal static class MeshGuardVisualDemo
    {
        internal const string ModelPath = "Assets/MeshGuardSamples/阀体曲面样本.prefab";
        internal const int Budget = 3600;

        internal static GameObject Load()
        {
            var existing = AssetDatabase.LoadAssetAtPath<GameObject>(ModelPath);
            if (existing != null) return existing;
            MeshGuardDemo.Load();
            var mesh = BuildSample();
            var material = new Material(Shader.Find("Standard")) { color = new Color(0.24f, 0.63f, 0.78f) };
            material.SetFloat("_Glossiness", 0.21f);
            var meshPath = AssetDatabase.GenerateUniqueAssetPath("Assets/MeshGuardSamples/阀体曲面.asset");
            var materialPath = AssetDatabase.GenerateUniqueAssetPath("Assets/MeshGuardSamples/阀体蓝.mat");
            AssetDatabase.CreateAsset(mesh, meshPath);
            AssetDatabase.CreateAsset(material, materialPath);
            var obj = new GameObject("阀体曲面样本");
            try
            {
                obj.AddComponent<MeshFilter>().sharedMesh = mesh;
                obj.AddComponent<MeshRenderer>().sharedMaterial = material;
                return PrefabUtility.SaveAsPrefabAsset(obj, ModelPath);
            }
            finally { Object.DestroyImmediate(obj); }
        }

        private static Mesh BuildSample()
        {
            const int rings = 52, segments = 96;
            var vertices = new List<Vector3> { new Vector3(0, 0.75f, 0) };
            var indices = new List<int>();
            for (int y = 1; y < rings; y++)
            {
                float angle = Mathf.PI * y / rings;
                for (int x = 0; x < segments; x++)
                {
                    float turn = Mathf.PI * 2 * x / segments;
                    var direction = new Vector3(Mathf.Sin(angle) * Mathf.Cos(turn), Mathf.Cos(angle),
                        Mathf.Sin(angle) * Mathf.Sin(turn));
                    float waist = Mathf.Sin(angle);
                    float ridges = 0.055f * Mathf.Cos(10 * turn) * waist * waist * waist;
                    float flange = 0.24f * Mathf.Exp(-48 * (direction.y + 0.40f) * (direction.y + 0.40f));
                    float port = 0.30f * Mathf.Pow(Mathf.Max(0, Vector3.Dot(direction,
                        new Vector3(0.5f, 0.22f, 0.83f).normalized)), 25);
                    vertices.Add(Vector3.Scale(direction * (1 + ridges + flange + port),
                        new Vector3(1.12f, 0.75f, 0.83f)));
                }
            }
            int bottom = vertices.Count;
            vertices.Add(new Vector3(0, -0.75f, 0));
            for (int x = 0; x < segments; x++)
            {
                int next = (x + 1) % segments;
                Add(0, 1 + next, 1 + x);
                for (int y = 0; y < rings - 2; y++)
                {
                    int here = 1 + y * segments + x, there = 1 + y * segments + next;
                    Add(here, there, here + segments);
                    Add(there, there + segments, here + segments);
                }
                Add(bottom, bottom - segments + x, bottom - segments + next);
            }
            var mesh = new Mesh { name = "SampleValveShell" };
            mesh.SetVertices(vertices);
            mesh.SetTriangles(indices, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;

            void Add(int a, int b, int c)
            {
                var normal = Vector3.Cross(vertices[b] - vertices[a], vertices[c] - vertices[a]);
                if (Vector3.Dot(normal, vertices[a] + vertices[b] + vertices[c]) < 0)
                    (b, c) = (c, b);
                indices.Add(a);
                indices.Add(b);
                indices.Add(c);
            }
        }

        public static void RunSmoke()
        {
            if (Load() == null) throw new InvalidOperationException("视觉样本创建失败。");
            var original = AssetDatabase.GetAssetDependencyHash(ModelPath);
            var run = MeshGuardVisualAgent.Optimize(ModelPath, Budget, MeshGuardVisualAgent.DefaultSsim,
                MeshGuardVisualAgent.DefaultIou, true);
            string measured = JsonUtility.ToJson(run, true);
            Debug.Log($"MESHGUARD_VISUAL_MEASURED {run.folder} {run.status} " +
                string.Join(" | ", run.attempts.Select(a => $"{a.profile} {a.triangles} {a.status} {a.minSsim:F4} {a.minIou:F4}")));
            string output = Environment.GetEnvironmentVariable("MESHGUARD_VISUAL_RESULT");
            if (!string.IsNullOrEmpty(output)) File.WriteAllText(output, measured);
            if (run.status != "released" || run.verified.views.Length != 8 ||
                !run.attempts.Any(attempt => attempt.status == "rejected_visual") ||
                AssetDatabase.GetAssetDependencyHash(ModelPath) != original)
                throw new InvalidOperationException("MESHGUARD_VISUAL_SMOKE_FAIL " + run.folder);
            var held = MeshGuardVisualAgent.Optimize(ModelPath, 32, 0.99f, 0.99f, true);
            if (held.status != "held" || !string.IsNullOrEmpty(held.outputPrefab))
                throw new InvalidOperationException("MESHGUARD_VISUAL_FAIL_CLOSED");
            Debug.Log("MESHGUARD_VISUAL_SMOKE_PASS " + held.folder);
        }
    }
}
