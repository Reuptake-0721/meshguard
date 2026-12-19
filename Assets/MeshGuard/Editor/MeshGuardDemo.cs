using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MoJianGuan
{
    internal static class MeshGuardDemo
    {
        private const string Folder = "Assets/MeshGuardSamples";
        internal const string Box = Folder + "/实训展台.obj";
        private const string MissingMaterial = Folder + "/材质缺失.prefab";
        private const string Sphere = Folder + "/圆形道具.prefab";

        internal static GameObject Load()
        {
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "MeshGuardSamples");
            if (!File.Exists(Box))
            {
                File.WriteAllText(Box, @"o DisplayCounter
v -1 0 -0.5
v 1 0 -0.5
v 1 1 -0.5
v -1 1 -0.5
v -1 0 0.5
v 1 0 0.5
v 1 1 0.5
v -1 1 0.5
f 4 3 2 1
f 5 6 7 8
f 1 2 6 5
f 8 7 3 4
f 2 3 7 6
f 5 8 4 1
");
                AssetDatabase.ImportAsset(Box, ImportAssetOptions.ForceSynchronousImport);
            }
            return AssetDatabase.LoadAssetAtPath<GameObject>(Box);
        }

        private static void CreateFixture(string path, PrimitiveType type, bool missingMaterial)
        {
            if (File.Exists(path)) return;
            var instance = GameObject.CreatePrimitive(type);
            try
            {
                Object.DestroyImmediate(instance.GetComponent<Collider>());
                if (missingMaterial) instance.GetComponent<MeshRenderer>().sharedMaterials = new Material[] { null };
                PrefabUtility.SaveAsPrefabAsset(instance, path, out bool saved);
                if (!saved) throw new InvalidOperationException("无法保存验证资产 " + path);
            }
            finally { Object.DestroyImmediate(instance); }
        }

        public static void RunSmoke()
        {
            Require(Load() != null, "OBJ import");
            string originalFile = File.ReadAllText(Box);
            string originalMeta = File.ReadAllText(Box + ".meta");
            CreateFixture(MissingMaterial, PrimitiveType.Cube, true);
            CreateFixture(Sphere, PrimitiveType.Sphere, false);
            var display = MeshGuardAgent.Run(Box, AssetUse.Display, 2000, true);
            Require(display.status == "passed" && display.before.triangles == 12 &&
                display.before.solidColliderCount == 0, "display without collider");
            var click = MeshGuardAgent.Run(Box, AssetUse.Clickable, 2000, false);
            Require(click.status == "held" && click.before.rayHits == 0 && click.before.rayCount == 3 &&
                click.before.supportsBoxRepair && click.outputAsset == null, "inspect-only permission");
            var invalidPlan = MeshGuardAgent.Execute(click.before,
                new Decision("pass", "deliberately wrong"), true, "验证");
            Require(invalidPlan.status == "held", "reject unsupported model decision");
            var repair = MeshGuardAgent.Run(Box, AssetUse.Clickable, 2000, true);
            Require(repair.status == "repaired" && repair.after.rayHits == 3 && repair.after.solidColliderCount == 1 &&
                repair.after.triangles == 12, "saved prefab verification");
            Require(File.ReadAllText(Box) == originalFile && File.ReadAllText(Box + ".meta") == originalMeta &&
                MeshGuardInspection.Inspect(Box, AssetUse.Clickable, 2000).rayHits == 0, "source untouched");
            var repeat = MeshGuardAgent.Run(repair.outputAsset, AssetUse.Clickable, 2000, true);
            Require(repeat.status == "passed" && repeat.outputAsset == null, "idempotent on fixed asset");
            var material = MeshGuardAgent.Run(MissingMaterial, AssetUse.Clickable, 2000, true);
            Require(material.status == "held" && material.before.missingOrBrokenMaterialSlots == 1, "missing material");
            var complex = MeshGuardAgent.Run(Sphere, AssetUse.Clickable, 2000, true);
            Require(complex.status == "held" && !complex.before.supportsBoxRepair, "complex shape");
            var budget = MeshGuardAgent.Run(Box, AssetUse.Clickable, 10, true);
            Require(budget.status == "held" && budget.before.triangles == 12, "budget gate");
            string output = Environment.GetEnvironmentVariable("MESHGUARD_TEST_RESULT");
            if (!string.IsNullOrWhiteSpace(output))
                File.WriteAllText(output, JsonUtility.ToJson(new SmokeResult
                {
                    unity = Application.unityVersion, display = display, click = click, repair = repair,
                    missingMaterial = material, complexShape = complex, overBudget = budget
                }, true));
            Debug.Log("MESHGUARD_SMOKE_PASS Unity " + Application.unityVersion + " 0/3 -> 3/3");
        }

        [Serializable]
        private sealed class SmokeResult
        {
            public string unity;
            public AgentRun display, click, repair, missingMaterial, complexShape, overBudget;
        }

        private static void Require(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException("MESHGUARD_SMOKE_FAIL " + label);
        }
    }
}
