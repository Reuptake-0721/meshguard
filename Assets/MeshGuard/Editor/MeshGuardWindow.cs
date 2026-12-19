using System;
using System.IO;
using System.Linq;
using Stopwatch = System.Diagnostics.Stopwatch;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;

namespace MoJianGuan
{
    internal sealed class MeshGuardWindow : EditorWindow
    {
        [SerializeField] private GameObject asset;
        [SerializeField] private int useIndex;
        [SerializeField] private int budget = 2000;
        [SerializeField] private int mode;
        [SerializeField] private int port = MeshGuardModel.DefaultPort;
        [SerializeField] private string model = MeshGuardModel.DefaultModel;
        [SerializeField] private bool includeVisual;
        [SerializeField] private bool showProcess;
        private UnityWebRequest request;
        private Stopwatch advisorClock;
        private AgentRun result;
        private string error;
        private Vector2 scroll;

        [MenuItem("模检官/打开质检工作台")]
        public static void Open()
        {
            var window = GetWindow<MeshGuardWindow>("模检官");
            window.minSize = new Vector2(470, 500);
            window.Show();
        }

        public static void OpenAtLaunch()
        {
            EditorApplication.delayCall += Open;
        }

        private void OnDisable()
        {
            if (request != null) CompleteAdvisor(request, "failed", "检查窗口关闭，本地模型请求已取消。", true);
        }

        private void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            using (new EditorGUILayout.VerticalScope())
            {
                EditorGUILayout.Space(12);
                EditorGUILayout.LabelField("模检官  |  3D 资产质检智能体", EditorStyles.largeLabel);
                EditorGUILayout.LabelField("按模型用途检查 · 生成可复验的修复副本", EditorStyles.miniLabel);
                EditorGUILayout.Space(8);
                if (GUILayout.Button("打开视觉质检与减面复验")) MeshGuardVisualWindow.Open();
                using (new EditorGUI.DisabledScope(request != null))
                {
                    EditorGUI.BeginChangeCheck();
                    using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                    {
                        EditorGUILayout.LabelField("01  输入资产与用途", EditorStyles.boldLabel);
                        asset = (GameObject)EditorGUILayout.ObjectField("模型或 Prefab", asset, typeof(GameObject), false);
                        if (GUILayout.Button("载入内置演示模型")) LoadSample();
                        if (asset != null)
                        {
                            var preview = AssetPreview.GetAssetPreview(asset);
                            var area = GUILayoutUtility.GetRect(100, 100, GUILayout.ExpandWidth(true));
                            if (preview != null) GUI.DrawTexture(area, preview, ScaleMode.ScaleToFit);
                            else if (AssetPreview.IsLoadingAssetPreview(asset.GetInstanceID())) Repaint();
                        }
                        useIndex = EditorGUILayout.Popup("用于", useIndex, new[] { "仅展示", "需要点击" });
                        budget = EditorGUILayout.IntField("三角面预算", budget);
                        includeVisual = EditorGUILayout.ToggleLeft("附加八视角视觉诊断", includeVisual);
                        mode = EditorGUILayout.Popup("决策模式", mode, new[] { "离线规则", "本地 AI（llama.cpp / LM Studio）" });
                        if (mode == 1)
                        {
                            port = EditorGUILayout.IntField("本地服务端口", port);
                            model = EditorGUILayout.TextField("模型 ID", model);
                        }
                    }
                    if (EditorGUI.EndChangeCheck()) { result = null; error = null; }
                    EditorGUILayout.Space(4);
                    using (new EditorGUI.DisabledScope(asset == null))
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        if (GUILayout.Button("只检查，不修改", GUILayout.Height(30))) Run(false);
                        if (GUILayout.Button("检查并允许生成修复副本", GUILayout.Height(30))) Run(true);
                    }
                }
                if (request != null) EditorGUILayout.HelpBox("正在等待本地模型给出处理决策…", MessageType.Info);
                if (!string.IsNullOrEmpty(error)) EditorGUILayout.HelpBox(error, MessageType.Error);
                if (result != null) DrawResult();
            }
            EditorGUILayout.EndScrollView();
        }

        private void LoadSample()
        {
            result = null;
            error = null;
            try { asset = MeshGuardDemo.Load(); }
            catch (Exception ex) { error = ex.Message; }
        }

        internal AgentRun StartModelCheck(GameObject target, AssetUse use, int triangleBudget, bool allowRepair)
        {
            if (request != null) throw new InvalidOperationException("上一项模型请求尚未结束。");
            asset = target;
            useIndex = (int)use;
            budget = triangleBudget;
            mode = 1;
            includeVisual = false;
            port = MeshGuardModel.DefaultPort;
            model = MeshGuardModel.DefaultModel;
            Run(allowRepair);
            if (result == null || !string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            return result;
        }

        private void Run(bool allowRepair)
        {
            if (request != null) return;
            error = null;
            result = null;
            showProcess = false;
            try
            {
                var use = (AssetUse)useIndex;
                var path = AssetDatabase.GetAssetPath(asset);
                var modelId = model?.Trim();
                result = MeshGuardAgent.Begin(path, use, budget, allowRepair,
                    mode == 0 ? "离线规则" : "本地 AI · " + modelId, includeVisual);
                bool canAskModel = mode == 1 && result.before.checksComplete && !result.tools.HasIncomplete;
                if (mode == 1)
                    result.tools.Plan(MeshGuardTool.Advisor, true,
                        canAskModel ? "尚未执行" : "前置检查不完整，本次没有调用模型。");
                if (!canAskModel)
                {
                    MeshGuardAgent.Finish(result);
                    return;
                }
                advisorClock = result.tools.Start(MeshGuardTool.Advisor);
                result.RefreshSteps();
                var pending = MeshGuardModel.CreateRequest(result.before, allowRepair, port, modelId);
                request = pending;
                EditorApplication.update += WatchAdvisor;
                pending.SendWebRequest().completed += _ => CompleteAdvisor(pending);
            }
            catch (Exception ex)
            {
                if (advisorClock != null) CompleteAdvisor(request, "failed", ex.Message, true);
                else error = ex.Message;
            }
        }

        private void WatchAdvisor()
        {
            if (request != null && result.tools.IsExpired(MeshGuardTool.Advisor, advisorClock))
                CompleteAdvisor(request, "timeout", "等待本地模型超时。", true);
        }

        private void CompleteAdvisor(UnityWebRequest pending, string status = "completed", string detail = null,
            bool abort = false)
        {
            if (request != pending || advisorClock == null) return;
            var run = result;
            request = null; // Invalidate this request before aborting it or processing a reply.
            EditorApplication.update -= WatchAdvisor;
            var clock = advisorClock;
            advisorClock = null;
            Decision decision = null;
            try
            {
                if (abort) pending?.Abort();
                else if (run.tools.IsExpired(MeshGuardTool.Advisor, clock) ||
                    pending.error?.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    status = "timeout";
                    detail = "等待本地模型超时。";
                }
                else
                {
                    decision = MeshGuardModel.ReadDecision(pending);
                    detail = "已收到格式有效的处理建议。";
                }
            }
            catch (Exception ex) { status = "failed"; detail = ex.Message; }
            finally { pending?.Dispose(); }
            if (!run.tools.Finish(MeshGuardTool.Advisor, clock, status, detail)) decision = null;
            MeshGuardAgent.Finish(run, decision);
            Repaint();
        }

        private void DrawResult()
        {
            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("02  质检结果", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox($"{result.Heading}\n{result.summary}",
                result.status == "held" || result.status == "unconfirmed" ? MessageType.Warning : MessageType.Info);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                var before = result.before;
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField(result.sourceAsset, EditorStyles.wordWrappedLabel);
                    if (GUILayout.Button("定位原件", GUILayout.Width(85)))
                        EditorGUIUtility.PingObject(AssetDatabase.LoadAssetAtPath<GameObject>(result.sourceAsset));
                }
                DrawMetric(MeshGuardTool.MeshReferences, "网格节点", $"{before.meshCount} 个");
                DrawMetric(MeshGuardTool.Triangles, "三角面数", $"{before.triangles:N0} / 预算 {before.triangleBudget:N0}");
                DrawMetric(MeshGuardTool.Materials, "异常材质槽", $"{before.missingOrBrokenMaterialSlots} 个");
                DrawMetric(MeshGuardTool.Rays, "点击射线", result.after == null ? $"{before.rayHits} / {before.rayCount}" :
                    $"{before.rayHits} / {before.rayCount}  →  副本 {result.after.rayHits} / {result.after.rayCount}");
                if (before.findings.Length > 0)
                    EditorGUILayout.LabelField("原件问题", EditorStyles.boldLabel);
                foreach (string finding in before.findings)
                    EditorGUILayout.LabelField("• " + finding, EditorStyles.wordWrappedLabel);
                if (!string.IsNullOrEmpty(result.advisorReview))
                    EditorGUILayout.HelpBox(result.advisorReview,
                        result.advisorAgrees ? MessageType.Info : MessageType.Warning);
                if (result.status == "held")
                {
                    string recommendation = result.allowRepair && MeshGuardAgent.Choose(before, true).action == "repair_box"
                        ? "已授权且符合盒形修复条件。可切换到离线规则，重新执行副本修复。"
                        : MeshGuardAgent.Choose(before, false).reason;
                    EditorGUILayout.LabelField("处理建议  " + recommendation, EditorStyles.wordWrappedLabel);
                }
                if (result.hasVerifiedCopy && GUILayout.Button("在 Project 中定位修复副本"))
                    EditorGUIUtility.PingObject(AssetDatabase.LoadAssetAtPath<GameObject>(result.outputAsset));
                if (result.visualReportFolder != null && GUILayout.Button("打开八视角诊断图目录"))
                    EditorUtility.RevealInFinder(result.visualReportFolder);
            }
            EditorGUILayout.Space(8);
            int attention = result.steps.Count(s => s.NeedsAttention);
            string hint = result.finalized && attention > 0 ? $"  ·  {attention} 项需核对" : "";
            showProcess = EditorGUILayout.Foldout(showProcess, "03  检查过程" + hint, true);
            if (showProcess) DrawProcess();
            using (new EditorGUI.DisabledScope(!result.finalized))
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("复制质检摘要"))
                {
                    EditorGUIUtility.systemCopyBuffer = result.ReadableSummary();
                    ShowNotification(new GUIContent("已复制质检摘要"));
                }
                if (GUILayout.Button("导出本次质检报告（JSON）")) ExportReport();
            }
        }

        private InspectionStep Step(MeshGuardTool tool) =>
            result.steps.FirstOrDefault(step => step.id == tool.ToString());

        private void DrawMetric(MeshGuardTool tool, string title, string value)
        {
            var step = Step(tool);
            string text = step?.status == "completed" ? value :
                step?.status == "not_run" && !step.required ? "未运行（本次不要求）" :
                step?.Label ?? "未确认";
            EditorGUILayout.LabelField(title, text);
        }

        private void DrawProcess()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("运行 ID", result.runId);
                var integrity = result.sourceIntegrity;
                string state = integrity.state == "matched" ? "检查前后一致" :
                    integrity.state == "changed" ? "检查前后不同" : "未核验";
                EditorGUILayout.LabelField("所选源文件 SHA-256", state);
                if (integrity.beforeSha256 != null)
                    EditorGUILayout.LabelField("检查前  " + integrity.beforeSha256, EditorStyles.wordWrappedMiniLabel);
                if (integrity.afterSha256 != null)
                    EditorGUILayout.LabelField("检查后  " + integrity.afterSha256, EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.Space(5);
                foreach (var step in result.steps)
                {
                    string required = step.required ? "必检 · " : "";
                    string elapsed = step.status == "not_run" || step.status == "running" || step.status == "forbidden"
                        ? "" : $"  ·  {step.elapsedMilliseconds:N0} ms";
                    EditorGUILayout.LabelField($"{required}{step.name}  ·  {step.Label}{elapsed}", EditorStyles.boldLabel);
                    if (result.finalized && step.NeedsAttention)
                        EditorGUILayout.HelpBox(step.summary, MessageType.Warning);
                    else EditorGUILayout.LabelField(step.summary, EditorStyles.wordWrappedLabel);
                    EditorGUILayout.Space(4);
                }
            }
        }

        private void ExportReport()
        {
            try
            {
                string path = EditorUtility.SaveFilePanel("导出质检报告", "", "模检官_" + result.runId.Substring(0, 8), "json");
                if (string.IsNullOrEmpty(path)) return;
                WriteReport(result, path);
            }
            catch (IOException) { error = "无法新建报告。请选择一个未使用的 JSON 文件名。"; }
            catch (Exception ex) { error = ex.Message; }
        }

        internal static void WriteReport(AgentRun run, string path)
        {
            if (!run.finalized) throw new InvalidOperationException("检查尚未结束，无法导出。");
            // Even a manually chosen existing path must never be overwritten.
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(file))
                writer.Write(JsonUtility.ToJson(run, true));
        }
    }
}
