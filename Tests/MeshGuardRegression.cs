// Copied into an isolated Editor assembly by Run-Regression.ps1. Never touches the working project's assets.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;
using Object = UnityEngine.Object;

namespace MoJianGuan
{
    internal static class MeshGuardRegression
    {
        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly HashSet<string> Ids = new HashSet<string>();
        private static MeshGuardWindow window;

        private static FieldInfo Field(string name) => typeof(MeshGuardWindow).GetField(name, Private);
        private static void Set(string name, object value) => Field(name).SetValue(window, value);
        private static void Invoke(string name, params object[] args) =>
            typeof(MeshGuardWindow).GetMethod(name, Private).Invoke(window, args);
        private static InspectionStep Step(AgentRun run, MeshGuardTool tool) =>
            run.steps.Single(s => s.id == tool.ToString());

        private static void Require(bool value, string message)
        {
            if (!value) throw new InvalidOperationException("MESHGUARD_REGRESSION_FAIL " + message);
        }

        private static string Hash(string path)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", "").ToLowerInvariant();
        }

        private static string[] Outputs() => Directory.Exists(MeshGuardAgent.OutputFolder)
            ? Directory.GetFiles(MeshGuardAgent.OutputFolder, "*", SearchOption.AllDirectories).OrderBy(p => p).ToArray()
            : Array.Empty<string>();

        private static AgentRun CheckWindow(GameObject asset, AssetUse use, bool allowRepair = false,
            bool visual = false, int budget = 2000)
        {
            Set("asset", asset);
            Set("useIndex", (int)use);
            Set("budget", budget);
            Set("mode", 0);
            Set("includeVisual", visual);
            Invoke("Run", allowRepair); // Same handler as the two workbench buttons.
            var run = (AgentRun)Field("result").GetValue(window);
            Require(run != null && run.finalized && Field("error").GetValue(window) == null, "workbench result");
            return run;
        }

        private static void Report(string test, AgentRun run, string expected)
        {
            Require(run.status == expected && run.finalized && Ids.Add(run.runId), test + " " + run.status);
            Require(run.completedRequiredSteps == run.steps.Count(s => s.required && s.status == "completed"),
                test + " required steps");
            if (expected == "passed" || expected == "repaired")
                Require(run.completedRequiredSteps == run.requiredSteps && !run.steps.Any(s => s.NeedsAttention),
                    test + " incomplete pass");
            if (File.Exists(run.sourceAsset))
                Require(run.sourceIntegrity.state == "matched" && run.sourceIntegrity.beforeSha256 == Hash(run.sourceAsset)
                    && run.sourceIntegrity.afterSha256 == Hash(run.sourceAsset), test + " source hash");
            string file = "Regression/" + test + ".json";
            MeshGuardWindow.WriteReport(run, file);
            var read = JsonUtility.FromJson<AgentRun>(File.ReadAllText(file));
            Require(read.status == expected && read.runId == run.runId && read.steps.Length == run.steps.Length &&
                read.hasVerifiedCopy == (expected == "repaired"), test + " report round trip");
            var text = run.ReadableSummary();
            Require(text.Contains(run.runId) && text.Contains(run.sourceAsset) &&
                (expected != "unconfirmed" || text.StartsWith("未确认")), test + " human summary");
            Require(text.IndexOf(run.summary, StringComparison.Ordinal) == text.LastIndexOf(run.summary, StringComparison.Ordinal)
                && (expected != "repaired" || text.Contains("副本复验  命中 3/3")), test + " unique summary and copy");
            File.WriteAllText("Regression/" + test + ".txt", text);
            Debug.Log($"MESHGUARD_CASE {test} {run.status} {run.completedRequiredSteps}/{run.requiredSteps} {run.sourceIntegrity.state}");
        }

        private static GameObject CreatePair(bool missingMesh)
        {
            var root = new GameObject("Pair");
            try
            {
                for (int index = 0; index < 2; ++index)
                {
                    var child = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    child.name = "Panel";
                    child.transform.SetParent(root.transform);
                    Object.DestroyImmediate(child.GetComponent<Collider>());
                    if (index == 0) continue;
                    if (missingMesh) child.GetComponent<MeshFilter>().sharedMesh = null;
                    else child.GetComponent<MeshRenderer>().sharedMaterials = new Material[] { null };
                }
                return PrefabUtility.SaveAsPrefabAsset(root, missingMesh ? "Assets/Lost.prefab" : "Assets/BadSlot.prefab");
            }
            finally { Object.DestroyImmediate(root); }
        }

        private static void CheckInterrupted(string box)
        {
            var timed = new MeshGuardToolRunner(false,
                tool => tool == MeshGuardTool.Rays ? TimeSpan.Zero : TimeSpan.FromSeconds(60));
            var timeout = MeshGuardAgent.Finish(MeshGuardAgent.Begin(box, AssetUse.Clickable, 10, false, "test", false, timed));
            Require(Step(timeout, MeshGuardTool.Rays).status == "timeout" && timeout.before.triangles == 12 &&
                timeout.before.findings.Any(f => f.Contains("超过")) && !timeout.before.Passes &&
                timeout.summary.Contains("超时"), "timeout keeps earlier findings");
            Report("timeout", timeout, "unconfirmed");

            var materials = new MeshGuardToolRunner(false,
                tool => tool == MeshGuardTool.Materials ? TimeSpan.Zero : TimeSpan.FromSeconds(60));
            var partial = MeshGuardAgent.Finish(MeshGuardAgent.Begin(box, AssetUse.Display, 2000, false, "test", false, materials));
            Require(!partial.before.Passes && MeshGuardAgent.Choose(partial.before, false).action == "hold",
                "incomplete display evidence must not pass");
            Report("partial", partial, "unconfirmed");

            var missing = MeshGuardAgent.Run("Assets/NoAssetHere.prefab", AssetUse.Display, 2000, false);
            Require(missing.sourceIntegrity.state == "unverified" && Step(missing, MeshGuardTool.Load).status == "failed" &&
                Step(missing, MeshGuardTool.Triangles).status == "not_run", "missing file");
            Report("missing", missing, "unconfirmed");

            var changed = MeshGuardAgent.Begin(box, AssetUse.Display, 2000, false, "test");
            MeshGuardAgent.Finish(changed, null, "previous-dependency-revision");
            Require(changed.summary.Contains("过期"), "stale evidence");
            Report("stale", changed, "unconfirmed");

            // Exercise the window watchdog without a model server. A late callback must stay inert.
            var tools = new MeshGuardToolRunner(false,
                tool => tool == MeshGuardTool.Advisor ? TimeSpan.Zero : TimeSpan.FromSeconds(60));
            var run = MeshGuardAgent.Begin(box, AssetUse.Display, 2000, false, "test", false, tools);
            tools.Plan(MeshGuardTool.Advisor, true);
            var pending = MeshGuardModel.CreateRequest(run.before, false, 1234, "test");
            Set("result", run);
            Set("advisorClock", tools.Start(MeshGuardTool.Advisor));
            Set("request", pending);
            Invoke("WatchAdvisor");
            var saved = JsonUtility.ToJson(run);
            Invoke("CompleteAdvisor", pending, "completed", null, false);
            Require(saved == JsonUtility.ToJson(run) && Step(run, MeshGuardTool.Advisor).status == "timeout",
                "late advisor reply");
            Report("late", run, "unconfirmed");
        }

        private static void CheckPermissions(Inspection evidence)
        {
            var denied = MeshGuardAgent.Execute(evidence, new Decision("save", "test"), false, "test");
            Require(Step(denied, MeshGuardTool.SaveOriginal).status == "forbidden" && !denied.hasVerifiedCopy &&
                denied.summary.Contains("禁止执行"), "save request");
            Report("denied", denied, "unconfirmed");
            var tools = new MeshGuardToolRunner(false);
            foreach (var operation in new[] { MeshGuardTool.SaveOriginal, MeshGuardTool.SaveCopy,
                MeshGuardTool.RepairBox, MeshGuardTool.Optimize, (MeshGuardTool)999 })
            {
                bool invoked = false;
                tools.TryRun(operation, () => invoked = true, x => x.ToString(), out _);
                Require(!invoked && tools.Steps.Last().status == "forbidden", "dispatch " + operation);
            }
            bool refused = false;
            try { MeshGuardWindow.WriteReport(denied, evidence.assetPath); }
            catch (IOException) { refused = true; }
            Require(refused, "report cannot replace source");
        }

        // No -quit: the actual editor window settles each request on EditorApplication.update.
        public static void RunWithModel()
        {
            Run();
            MeshGuardWindow.Open();
            window = EditorWindow.GetWindow<MeshGuardWindow>();
            const string box = MeshGuardDemo.Box;
            string sha = Hash(box), meta = Hash(box + ".meta");
            var cases = new[]
            {
                ("ai-display", AssetUse.Display, 2000, false, "passed"),
                ("ai-click", AssetUse.Clickable, 2000, false, "held"),
                ("ai-budget", AssetUse.Display, 10, false, "held"),
                ("ai-material", AssetUse.Display, 2000, false, "held"),
                ("ai-blocked", AssetUse.Clickable, 10, true, "held"),
                ("ai-copy", AssetUse.Clickable, 2000, true, "repaired"),
                ("ai-recheck", AssetUse.Clickable, 2000, false, "passed")
            };
            int index = 0;
            AgentRun active = null;
            double deadline = 0;
            string[] outputs = null;
            string copy = null;
            EditorApplication.update += Next;
            void Next()
            {
                try
                {
                    var (label, use, budget, allowRepair, expected) = cases[index];
                    if (active == null)
                    {
                        outputs = Outputs();
                        var target = label == "ai-material" ? "Assets/BadSlot.prefab" : label == "ai-recheck" ? copy : box;
                        deadline = EditorApplication.timeSinceStartup + 90;
                        active = window.StartModelCheck(AssetDatabase.LoadAssetAtPath<GameObject>(target),
                            use, budget, allowRepair);
                        return;
                    }
                    if (!active.finalized && EditorApplication.timeSinceStartup < deadline) return;
                    Require(active.finalized, label + " editor timeout");
                    var advisor = Step(active, MeshGuardTool.Advisor);
                    Debug.Log($"MESHGUARD_AI {label} {advisor.status} {advisor.elapsedMilliseconds} ms {active.decision.action} {active.status}");
                    if (active.status != expected) MeshGuardWindow.WriteReport(active, "Regression/" + label + "-failed.json");
                    Report(label, active, expected);
                    Require(advisor.status == "completed" && active.advisorAgrees &&
                        !string.IsNullOrEmpty(active.advisorReview), label + " " + advisor.summary);
                    Require(sha == Hash(box) && meta == Hash(box + ".meta"), label + " changed source");
                    if (expected != "repaired") Require(outputs.SequenceEqual(Outputs()), label + " wrote an asset");
                    else
                    {
                        copy = active.outputAsset;
                        Require(active.after.rayHits == 3 && active.before.rayHits == 0 &&
                            copy != box && File.Exists(copy), "model copy");
                    }
                    if (++index < cases.Length) { active = null; return; }
                    Debug.Log("MESHGUARD_LIVE_PASS " + cases.Length + " real model responses");
                    Stop(0);
                }
                catch (Exception ex) { Debug.LogException(ex); Stop(1); }
            }
            void Stop(int code)
            {
                EditorApplication.update -= Next;
                window.Close();
                EditorApplication.Exit(code);
            }
        }

        public static void Run()
        {
            if (!Application.isBatchMode || !File.Exists("MeshGuardTestOnly"))
                throw new InvalidOperationException("Use Tests/Run-Regression.ps1 in an isolated project.");
            Directory.CreateDirectory("Regression");
            MeshGuardWindow.Open();
            window = EditorWindow.GetWindow<MeshGuardWindow>();
            try
            {
                Invoke("LoadSample");
                var sample = (GameObject)Field("asset").GetValue(window);
                const string box = MeshGuardDemo.Box;
                string sha = Hash(box), meta = Hash(box + ".meta");
                var originalOutputs = Outputs();
                var display = CheckWindow(sample, AssetUse.Display);
                Require(display.before.triangles == 12 && !display.allowRepair &&
                    Step(display, MeshGuardTool.Rays).status == "not_run", "display");
                Report("display", display, "passed");
                string facts = MeshGuardModel.Facts(display.before, false);
                Require(!facts.Contains("射线") && !facts.Contains("0/0"), "no unmeasured data in model input");
                var conflict = MeshGuardAgent.Begin(box, AssetUse.Display, 2000, false, "test");
                conflict.tools.Plan(MeshGuardTool.Advisor, true);
                var clock = conflict.tools.Start(MeshGuardTool.Advisor);
                conflict.tools.Finish(MeshGuardTool.Advisor, clock, "completed", "test");
                MeshGuardAgent.Finish(conflict, new Decision("hold", "射线命中 0/0"));
                Require(conflict.status == "passed" && !conflict.advisorAgrees &&
                    conflict.advisorReview.Contains("未采纳") && !conflict.ReadableSummary().Contains("0/0"),
                    "contradictory advice must not rewrite Unity's result");
                var click = CheckWindow(sample, AssetUse.Clickable);
                Require(click.before.rayHits == 0 && click.before.rayCount == 3 &&
                    click.before.findings.Any(f => f.Contains("+X、+Y、+Z")), "click directions");
                Report("click", click, "held");
                CheckInterrupted(box);
                CheckPermissions(display.before);
                var broken = CreatePair(true);
                var incomplete = CheckWindow(broken, AssetUse.Display);
                Require(incomplete.summary.Contains("Panel[2]") && !incomplete.before.Passes &&
                    Step(incomplete, MeshGuardTool.MeshReferences).status == "failed" &&
                    Step(incomplete, MeshGuardTool.Materials).status == "not_run", "missing sibling");
                Report("broken", incomplete, "unconfirmed");
                Report("blockedRepair", CheckWindow(broken, AssetUse.Clickable, true), "unconfirmed");
                var material = CheckWindow(CreatePair(false), AssetUse.Display);
                Require(material.before.findings.Any(f => f.Contains("Panel[2]") && f.Contains("材质槽 1") &&
                    f.Contains("未指定材质")), "same-name siblings");
                Report("material", material, "held");
                var curved = MeshGuardVisualDemo.Load();
                var visual = CheckWindow(curved, AssetUse.Display, false, true, 20000);
                Require(File.Exists(Path.Combine(visual.visualReportFolder, "八视角.png")) &&
                    Step(visual, MeshGuardTool.Optimize).status == "not_run", "visual inspection only");
                Report("visual", visual, "passed");
                Require(originalOutputs.SequenceEqual(Outputs()), "unexpected repair output");
                var repaired = CheckWindow(sample, AssetUse.Clickable, true);
                Require(repaired.outputAsset != box && repaired.after.rayHits == 3 &&
                    MeshGuardInspection.Inspect(repaired.outputAsset, AssetUse.Clickable, 2000).Passes, "reloaded copy");
                Report("copy", repaired, "repaired");
                Require(sha == Hash(box) && meta == Hash(box + ".meta"), "OBJ or importer changed");
                MeshGuardDemo.RunSmoke();
                MeshGuardVisualDemo.RunSmoke();
                Require(sha == Hash(box) && meta == Hash(box + ".meta"), "legacy regression changed source");
                Debug.Log($"MESHGUARD_REGRESSION_PASS {Ids.Count} reports, source and meta unchanged, Unity {Application.unityVersion}");
            }
            finally { window.Close(); }
        }
    }
}
