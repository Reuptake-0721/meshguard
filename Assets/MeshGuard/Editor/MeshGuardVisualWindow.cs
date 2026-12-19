using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace MoJianGuan
{
    internal sealed class MeshGuardVisualWindow : EditorWindow
    {
        [SerializeField] private GameObject asset;
        [SerializeField] private int budget = MeshGuardVisualDemo.Budget;
        [SerializeField] private float ssim = MeshGuardVisualAgent.DefaultSsim;
        [SerializeField] private float iou = MeshGuardVisualAgent.DefaultIou;
        private VisualReport report;
        private Texture2D image;
        private string error;
        private string legend;
        private Vector2 scroll;

        [MenuItem("模检官/打开视觉质检")]
        internal static void Open()
        {
            var window = GetWindow<MeshGuardVisualWindow>("模检官 · 视觉质检");
            window.minSize = new Vector2(555, 620);
        }

        private void OnDisable() => ClearImage();

        private void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.LabelField("视觉质检与减面复验", EditorStyles.largeLabel);
            EditorGUILayout.HelpBox("同一模型从八个视角拍摄。减面候选必须同时达到三角面预算和视觉门槛，才会另存副本。", MessageType.Info);
            EditorGUI.BeginChangeCheck();
            asset = (GameObject)EditorGUILayout.ObjectField("源模型", asset, typeof(GameObject), false);
            budget = EditorGUILayout.IntField("三角面预算", budget);
            ssim = EditorGUILayout.FloatField("最差视角 SSIM 下限", ssim);
            iou = EditorGUILayout.FloatField("最差视角轮廓重合度下限", iou);
            if (EditorGUI.EndChangeCheck()) ClearResult();
            if (GUILayout.Button("载入内置曲面样本"))
            {
                ClearResult();
                try
                {
                    asset = MeshGuardVisualDemo.Load();
                    budget = MeshGuardVisualDemo.Budget;
                    ssim = MeshGuardVisualAgent.DefaultSsim;
                    iou = MeshGuardVisualAgent.DefaultIou;
                }
                catch (Exception ex) { error = ex.Message; }
            }
            using (new EditorGUI.DisabledScope(asset == null))
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("拍摄诊断图", GUILayout.Height(29))) Run(false);
                if (GUILayout.Button("减面、复验并允许生成副本", GUILayout.Height(29))) Run(true);
            }
            if (error != null) EditorGUILayout.HelpBox(error, MessageType.Error);
            if (report != null) DrawReport();
            EditorGUILayout.EndScrollView();
        }

        private void Run(bool optimize)
        {
            ClearResult();
            try
            {
                EditorUtility.DisplayProgressBar("模检官 · 视觉质检", "正在拍摄并对比固定视角…", 0.5f);
                string path = AssetDatabase.GetAssetPath(asset);
                report = optimize ? MeshGuardVisualAgent.Optimize(path, budget, ssim, iou, optimize) :
                    MeshGuardVisualAgent.Diagnose(path);
                var toShow = report.verified ?? report.attempts.LastOrDefault(a => a.comparison != null);
                if (toShow != null) ShowComparison(toShow);
                else ShowImage("四通道.png", "左上 RGB · 右上世界法线 · 左下深度 · 右下线框");
            }
            catch (Exception ex) { error = ex.Message; }
            finally { EditorUtility.ClearProgressBar(); }
        }

        private void DrawReport()
        {
            EditorGUILayout.Space(6);
            string summary = report.status == "released" ?
                $"复验通过 · {report.sourceTriangles:N0} → {report.verified.triangles:N0} 三角面" :
                report.status == "held" ? "候选未同时通过预算和视觉门槛，待人工处理。" :
                report.status == "within_budget" ? "原模型已符合本次三角面预算。" : "诊断图已生成。";
            EditorGUILayout.HelpBox(summary, report.status == "held" ? MessageType.Warning : MessageType.Info);
            foreach (var attempt in report.attempts)
            {
                string status = attempt.status == "passed" ? "通过候选验收" :
                    attempt.status == "rejected_visual" ? "视觉验收退回" : "面数或网格条件不符";
                string scores = attempt.views == null ? "" :
                    $"  |  SSIM {attempt.minSsim:F3}  ·  轮廓 {attempt.minIou:P1}";
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField($"{attempt.profile} · {attempt.triangles:N0} 面 · {status}{scores}",
                        EditorStyles.wordWrappedLabel);
                    if (attempt.comparison != null && GUILayout.Button("对比", GUILayout.Width(50)))
                        ShowComparison(attempt);
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("四通道"))
                    ShowImage("四通道.png", "左上 RGB · 右上世界法线 · 左下深度 · 右下线框");
                if (GUILayout.Button("八视角")) ShowImage("八视角.png", "固定机位 1–8，从左到右、从上到下");
                if (report.verified != null && GUILayout.Button("最终复验")) ShowComparison(report.verified);
                if (GUILayout.Button("报告文件夹")) EditorUtility.RevealInFinder(report.folder);
            }
            if (report.outputPrefab != null && GUILayout.Button("在 Project 中定位减面副本"))
                EditorGUIUtility.PingObject(AssetDatabase.LoadAssetAtPath<GameObject>(report.outputPrefab));
            if (image != null)
            {
                EditorGUILayout.LabelField(legend, EditorStyles.wordWrappedMiniLabel);
                var rect = GUILayoutUtility.GetAspectRect((float)image.width / image.height);
                GUI.DrawTexture(rect, image, ScaleMode.ScaleToFit);
            }
        }

        private void ShowComparison(VisualAttempt attempt) => ShowImage(attempt.comparison,
            $"视角 {attempt.worstView}  |  上排 原图 / 候选 / 差分  ·  下排 原线框 / 候选线框 / 候选法线");

        private void ShowImage(string filename, string description)
        {
            ClearImage();
            try
            {
                image = new Texture2D(2, 2);
                if (!image.LoadImage(File.ReadAllBytes(Path.Combine(report.folder, filename))))
                    throw new InvalidOperationException("无法读取诊断图。");
                legend = description;
            }
            catch (Exception ex) { ClearImage(); error = ex.Message; }
        }

        private void ClearResult() { report = null; error = null; ClearImage(); }

        private void ClearImage()
        {
            if (image != null) DestroyImmediate(image);
            image = null;
        }
    }
}
