using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;

namespace MoJianGuan
{
    [Serializable]
    public sealed class Decision
    {
        public string action;
        public string reason;

        public Decision(string action, string reason)
        {
            this.action = action;
            this.reason = reason;
        }
    }

    [Serializable]
    public sealed class AgentRun
    {
        public string runId;
        public string mode;
        public string status;
        public string summary;
        public string sourceAsset;
        public bool allowRepair;
        public bool hasVerifiedCopy;
        public int requiredSteps;
        public int completedRequiredSteps;
        public Decision decision;
        public string advisorReview;
        public bool advisorAgrees;
        public string outputAsset;
        public Inspection before;
        public Inspection after;
        public InspectionStep[] steps;
        public SourceIntegrity sourceIntegrity;
        public string visualReportFolder;
        public string[] trace;

        [NonSerialized] internal MeshGuardToolRunner tools;
        [NonSerialized] internal bool finalized;

        internal string Heading
        {
            get
            {
                string verdict = status == "passed" ? "通过" : status == "repaired" ? "修复副本已通过复验" :
                    status == "held" ? "发现问题" : status == "running" ? "检查中" : "未确认";
                string access = allowRepair ? "允许修复副本" : "只读";
                return $"{verdict} · {access} · {mode} · 必检完成 {completedRequiredSteps}/{requiredSteps}";
            }
        }

        internal string ReadableSummary()
        {
            var lines = new List<string>
            {
                Heading, summary, "原件  " + sourceAsset,
                "用途  " + (before.use == AssetUse.Clickable ? "需要点击" : "仅展示"),
                "原件 SHA-256  " + (sourceIntegrity.state == "matched" ? "检查前后一致" :
                    sourceIntegrity.state == "changed" ? "检查前后不同" : "未核验")
            };
            foreach (var step in steps)
            {
                string line = $"{step.name} · {step.Label} · {step.summary}";
                if (line != summary && (step.NeedsAttention || step.id == nameof(MeshGuardTool.Triangles) ||
                    step.id == nameof(MeshGuardTool.Materials) || step.id == nameof(MeshGuardTool.Rays)))
                    lines.Add(line);
            }
            foreach (var issue in before.findings) lines.Add("原件问题  " + issue);
            if (!string.IsNullOrEmpty(advisorReview)) lines.Add(advisorReview);
            if (hasVerifiedCopy) lines.Add($"副本复验  命中 {after.rayHits}/{after.rayCount}  {outputAsset}");
            lines.Add("运行 ID  " + runId);
            return string.Join(Environment.NewLine, lines);
        }

        internal void RefreshSteps()
        {
            steps = tools.Steps;
            allowRepair = tools.AllowsRepair;
            hasVerifiedCopy = after?.Passes == true && !string.IsNullOrEmpty(outputAsset);
            requiredSteps = steps.Count(s => s.required);
            completedRequiredSteps = steps.Count(s => s.required && s.status == "completed");
            var advisor = steps.FirstOrDefault(s => s.id == nameof(MeshGuardTool.Advisor));
            if (finalized && advisor?.status == "completed" && decision != null)
            {
                // The model proposes an action. Only verified tool results can establish the outcome.
                advisorAgrees = decision.action == MeshGuardAgent.Choose(before, allowRepair).action &&
                    ((decision.action == "pass" && status == "passed") ||
                     (decision.action == "hold" && status == "held") ||
                     (decision.action == "repair_box" && status == "repaired"));
                string action = decision.action == "pass" ? "通过" :
                    decision.action == "repair_box" ? "生成碰撞体副本" : "暂缓放行";
                advisorReview = $"AI 建议{action} · {advisor.elapsedMilliseconds:N0} ms · " +
                    (advisorAgrees ? "与复核结果一致" :
                        decision.action == "hold" && status == "held" ? "模型暂缓修复，未生成副本" : "未采纳，以检查结果为准");
                // Preserve the original rationale in the JSON. Do not present claims about unmeasured clicks.
                string reason = decision.reason ?? "";
                bool unsupported = before.use == AssetUse.Display &&
                    new[] { "射线", "点击", "命中", "碰撞", "0/0" }.Any(reason.Contains);
                if (advisorAgrees && !unsupported && reason.Length > 0) advisorReview += "\n" + reason;
            }
            trace = steps.Select(s => $"{s.name} · {s.Label} · {s.summary}").ToArray();
        }
    }

    public static class MeshGuardAgent
    {
        internal const string OutputFolder = "Assets/MeshGuardOutput";

        public static AgentRun Run(string path, AssetUse use, int budget, bool allowRepair)
        {
            return Finish(Begin(path, use, budget, allowRepair, "离线规则"));
        }

        internal static AgentRun Begin(string path, AssetUse use, int budget, bool allowRepair,
            string mode, bool includeVisual = false, MeshGuardToolRunner tools = null)
        {
            tools = tools ?? new MeshGuardToolRunner(allowRepair);
            if (tools.AllowsRepair != allowRepair) throw new ArgumentException("执行权限与本次检查模式不一致。");
            var run = new AgentRun
            {
                runId = Guid.NewGuid().ToString("N"), mode = mode, sourceAsset = path, tools = tools,
                status = "running", summary = "正在检查资产。", sourceIntegrity = new SourceIntegrity(),
                before = new Inspection
                {
                    assetPath = path, use = use, triangleBudget = budget, findings = Array.Empty<string>()
                }
            };
            tools.Plan(MeshGuardTool.SourceBefore, true);
            tools.Plan(MeshGuardTool.Load, true);
            tools.Plan(MeshGuardTool.Preview, true);
            tools.Plan(MeshGuardTool.MeshReferences, true);
            tools.Plan(MeshGuardTool.Triangles, true);
            tools.Plan(MeshGuardTool.Materials, true);
            tools.Plan(MeshGuardTool.Rays, use == AssetUse.Clickable,
                use == AssetUse.Display ? "仅展示用途，无需点击射线。" : "尚未执行");
            tools.Plan(MeshGuardTool.Visual, includeVisual, includeVisual ? "尚未执行" : "本次未选择视觉诊断。");
            tools.Plan(MeshGuardTool.Advisor, false, "本次未调用本地模型。");

            if (tools.TryRun(MeshGuardTool.SourceBefore, () => HashAsset(path), _ => "已读取原始资产文件的 SHA-256。",
                out string beforeHash)) run.sourceIntegrity.beforeSha256 = beforeHash;
            if (tools.TryRun(MeshGuardTool.Load, () =>
                {
                    MeshGuardInspection.ValidateRequest(use, budget);
                    var asset = MeshGuardInspection.LoadStaticAsset(path);
                    run.before.dependencyHash = AssetDatabase.GetAssetDependencyHash(path).ToString();
                    return asset;
                }, asset => $"已加载 {asset.name}。", out GameObject source))
            {
                tools.TryRun(MeshGuardTool.Preview, () => MeshGuardInspection.InPreview(source, instance =>
                {
                    MeshGuardInspection.Analyze(instance, run.before, tools);
                    return true;
                }), _ => "临时预览场景已打开并关闭。", out _);
                if (includeVisual && tools.TryRun(MeshGuardTool.Visual, () => MeshGuardVisualAgent.Diagnose(path),
                    visual => "八个固定视角已取得可见画面，诊断图存于旁路报告目录。",
                    out VisualReport visualResult)) run.visualReportFolder = visualResult.folder;
            }
            run.RefreshSteps();
            return run;
        }

        public static Decision Choose(Inspection evidence, bool allowRepair)
        {
            if (!evidence.checksComplete)
                return new Decision("hold", "模型检查尚未完成，请核对缺失的证据。");
            if (evidence.Passes)
                return new Decision("pass", "资产符合本次用途和预算。");
            if (CanRepair(evidence) && allowRepair)
                return new Decision("repair_box", "可点击盒形模型缺少碰撞体，可以补到新 Prefab 并复测。");
            if (CanRepair(evidence))
                return new Decision("hold", "可生成碰撞体修复副本，请选择允许生成副本后再运行。");
            return new Decision("hold", "存在本工具不能自动处理的检查项，请查看证据。");
        }

        private static bool CanRepair(Inspection evidence) =>
            evidence.checksComplete && evidence.use == AssetUse.Clickable && !evidence.HasBlockingIssue && !evidence.Passes &&
            evidence.supportsBoxRepair;

        public static AgentRun Execute(Inspection evidence, Decision decision, bool allowRepair, string mode)
        {
            if (evidence == null) throw new ArgumentNullException(nameof(evidence));
            var run = Begin(evidence.assetPath, evidence.use, evidence.triangleBudget, allowRepair, mode);
            return Finish(run, decision, evidence.dependencyHash);
        }

        internal static AgentRun Finish(AgentRun run, Decision decision = null, string expectedDependencyHash = null)
        {
            if (run.finalized) return run;
            var tools = run.tools;
            bool stale = expectedDependencyHash != null && expectedDependencyHash != run.before.dependencyHash;
            run.decision = decision ?? (tools.HasIncomplete || stale
                ? new Decision("hold", "检查证据不完整，需要重新核验。") : Choose(run.before, tools.AllowsRepair));

            string action = run.decision.action;
            if (action != "pass" && action != "hold")
            {
                tools.Plan(MeshGuardTool.RepairBox, false, "尚未执行碰撞体修复。");
                tools.Plan(MeshGuardTool.SaveCopy, false, "尚未生成副本。");
                tools.Plan(MeshGuardTool.VerifyCopy, false, "没有副本可供复验。");
                if (action == "repair_box")
                {
                    if (!tools.AllowsRepair)
                        tools.Start(MeshGuardTool.RepairBox);
                    else if (!tools.HasIncomplete && !stale && CanRepair(run.before))
                        Repair(run);
                    else
                        tools.Refuse(MeshGuardTool.RepairBox, "当前证据不满足修复条件。");
                }
                else if (action == "save" || action == "save_original")
                    tools.Start(MeshGuardTool.SaveOriginal);
                else if (action == "save_copy")
                    tools.Refuse(MeshGuardTool.SaveCopy, "必须在明确授权的修复分支通过预验后，才能保存副本。");
                else if (action == "optimize" || action == "simplify")
                    tools.Refuse(MeshGuardTool.Optimize, "减面工具仅接受视觉质检窗口中的明确授权。");
                else
                    tools.Refuse((MeshGuardTool)(-1), "未登记的决策不能分发到工具执行层。");
            }
            else
            {
                tools.Plan(MeshGuardTool.RepairBox, false,
                    tools.AllowsRepair ? "本次未触发修复。" : "只读检查不执行修复。");
                tools.Plan(MeshGuardTool.SaveCopy, false, "未生成修复副本。");
                tools.Plan(MeshGuardTool.VerifyCopy, false, "没有副本可供复验。");
            }
            tools.Plan(MeshGuardTool.Optimize, false, "减面由视觉质检窗口单独授权。");
            tools.Plan(MeshGuardTool.SaveOriginal, false, "本工具不保存原始资产。");

            string beforeHash = run.sourceIntegrity.beforeSha256;
            tools.Plan(MeshGuardTool.SourceAfter, true);
            if (tools.TryRun(MeshGuardTool.SourceAfter, () => HashAsset(run.sourceAsset), hash =>
                beforeHash == null ? "已读取检查后的 SHA-256，检查前缺少指纹。" :
                hash == beforeHash ? "检查前后的原始资产文件 SHA-256 一致。" :
                "检查前后的原始资产文件 SHA-256 不一致。", out string afterHash))
                run.sourceIntegrity.afterSha256 = afterHash;
            if (beforeHash != null && run.sourceIntegrity.afterSha256 != null)
                run.sourceIntegrity.state = beforeHash == run.sourceIntegrity.afterSha256 ? "matched" : "changed";
            tools.Plan(MeshGuardTool.DependencyAfter, true, "加载时未取得依赖指纹，无法复核。");
            if (!string.IsNullOrEmpty(run.before.dependencyHash))
            {
                if (tools.TryRun(MeshGuardTool.DependencyAfter,
                    () => AssetDatabase.GetAssetDependencyHash(run.sourceAsset).ToString() == run.before.dependencyHash,
                    same => same ? "Unity 依赖指纹一致。" : "Unity 依赖在本次检查期间发生变化。",
                    out bool sameDependency)) stale |= !sameDependency;
            }

            if (tools.HasIncomplete || !run.before.checksComplete || run.sourceIntegrity.state != "matched" || stale)
            {
                run.status = "unconfirmed";
                var blocker = tools.Steps.FirstOrDefault(s => s.NeedsAttention && s.status != "not_run")
                    ?? tools.Steps.FirstOrDefault(s => s.NeedsAttention);
                run.summary = stale ? "检查证据已过期，请重新核验。"
                    : run.sourceIntegrity.state == "changed" ? "原始资产文件在本次检查期间发生变化。"
                    : blocker != null ? $"{blocker.name} · {blocker.Label} · {blocker.summary}"
                    : "检查证据不完整，请重新核验。";
            }
            else if (run.after?.Passes == true)
            {
                run.status = "repaired";
                run.summary = "修复副本已保存并通过重载复验。";
            }
            else if (run.before.Passes)
            {
                run.status = "passed";
                run.summary = "本次必检项全部完成，符合所选用途与预算。";
            }
            else
            {
                run.status = "held";
                run.summary = "本次检查发现问题，请查看检查结果。";
            }
            foreach (var step in tools.Steps)
                if (step.required && step.status == "not_run" && step.summary == "尚未执行")
                    step.summary = "前置检查未完成，本项没有执行。";
            run.finalized = true;
            run.RefreshSteps();
            return run;
        }

        private static string HashAsset(string path)
        {
            MeshGuardInspection.ValidatePath(path);
            var project = Path.GetDirectoryName(Application.dataPath);
            using (var file = File.Open(Path.Combine(project, path), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha256 = SHA256.Create())
                return BitConverter.ToString(sha256.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }

        private static void Repair(AgentRun run)
        {
            var tools = run.tools;
            tools.Plan(MeshGuardTool.RepairBox, true);
            tools.Plan(MeshGuardTool.SaveCopy, true);
            tools.Plan(MeshGuardTool.VerifyCopy, true);
            var evidence = run.before;
            string destination = null;
            bool verified = false;
            try
            {
                // Persist only from this authorized branch, and only after testing its temporary instance.
                var source = MeshGuardInspection.LoadStaticAsset(evidence.assetPath);
                MeshGuardInspection.InPreview(source, instance =>
                {
                    if (!tools.TryRun(MeshGuardTool.RepairBox, () =>
                    {
                        if (AssetDatabase.GetAssetDependencyHash(evidence.assetPath).ToString() != evidence.dependencyHash ||
                            HashAsset(evidence.assetPath) != run.sourceIntegrity.beforeSha256)
                            throw new InvalidOperationException("原始资产或依赖在生成副本前已变化。");
                        var fresh = MeshGuardInspection.Analyze(instance, evidence.assetPath, evidence.use, evidence.triangleBudget);
                        if (!CanRepair(fresh)) throw new InvalidOperationException("当前资产已不满足自动修复条件。");
                        var bounds = MeshGuardInspection.LocalBounds(instance.transform,
                            instance.GetComponentsInChildren<MeshFilter>(true));
                        var collider = instance.AddComponent<BoxCollider>();
                        collider.center = bounds.center;
                        collider.size = bounds.size;
                        var checkedCopy = MeshGuardInspection.Analyze(instance, evidence.assetPath, evidence.use, evidence.triangleBudget);
                        if (!checkedCopy.Passes) throw new InvalidOperationException("临时副本的射线预验未通过。");
                        return checkedCopy;
                    }, copy => $"临时副本命中 {copy.rayHits}/{copy.rayCount}。", out _)) return false;

                    return tools.TryRun(MeshGuardTool.SaveCopy, () =>
                    {
                        if (!AssetDatabase.IsValidFolder(OutputFolder)) AssetDatabase.CreateFolder("Assets", "MeshGuardOutput");
                        destination = AssetDatabase.GenerateUniqueAssetPath(
                            $"{OutputFolder}/{source.name}_碰撞体修复.prefab");
                        PrefabUtility.SaveAsPrefabAsset(instance, destination, out bool saved);
                        if (!saved) throw new InvalidOperationException("Unity 未能保存修复副本。");
                        return destination;
                    }, path => $"已保存新 Prefab：{path}", out _);
                });
                if (!tools.IsCompleted(MeshGuardTool.SaveCopy)) return;
                verified = tools.TryRun(MeshGuardTool.VerifyCopy, () =>
                {
                    var after = MeshGuardInspection.Inspect(destination, evidence.use, evidence.triangleBudget);
                    if (!after.Passes) throw new InvalidOperationException("重新加载修复副本后，复验未通过。");
                    return after;
                }, after => $"重新加载副本后命中 {after.rayHits}/{after.rayCount}。", out run.after);
                if (verified) run.outputAsset = destination;
            }
            catch (Exception ex)
            {
                var step = tools.IsCompleted(MeshGuardTool.RepairBox) ? MeshGuardTool.VerifyCopy : MeshGuardTool.RepairBox;
                tools.RecordFailure(step, ex.Message);
            }
            finally
            {
                if (!verified && destination != null && AssetDatabase.LoadMainAssetAtPath(destination) != null &&
                    !AssetDatabase.DeleteAsset(destination))
                    Debug.LogError($"未能清理未通过复验的副本 {destination}");
            }
        }
    }
}
