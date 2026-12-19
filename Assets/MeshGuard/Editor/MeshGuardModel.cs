using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;

namespace MoJianGuan
{
    internal static class MeshGuardModel
    {
        internal const int DefaultPort = 1234;
        internal const string DefaultModel = "meshguard";
        private const string Rules =
            "你是 Unity 质检助手。请判断下一步操作。按顺序检查以下规则，命中一条立即返回对应的 action。\n" +
            "1. 面数超过预算或异常材质槽数大于 0：hold。\n" +
            "2. 需要点击，射线未全部命中，几何适合补碰撞体，且用户已授权新建副本：repair_box。\n" +
            "3. 需要点击但射线未全部命中，且不满足第 2 条：hold。\n" +
            "4. 其余情况：pass。\n" +
            "reason 用一句简短中文引用本次证据，解释选项。只引用提供的数据，不推测其他结果。只输出 JSON。";

        [Serializable]
        private sealed class Message
        {
            public string role, content;
            public Message(string role, string content) { this.role = role; this.content = content; }
        }

        [Serializable]
        private sealed class Request
        {
            public string model;
            public Message[] messages;
            public float temperature = 0;
            public int max_tokens = 768;
        }

        [Serializable]
        private sealed class Choice { public Message message; }

        [Serializable]
        private sealed class Response { public Choice[] choices; }

        internal static string Facts(Inspection evidence, bool allowRepair)
        {
            if (!evidence.checksComplete) throw new InvalidOperationException("检查数据不完整，已跳过模型建议。");
            bool clickable = evidence.use == AssetUse.Clickable;
            string facts = (clickable ? "需要点击。" : "仅展示。") +
                $"三角面数 {evidence.triangles}，预算 {evidence.triangleBudget}，异常材质槽数 {evidence.missingOrBrokenMaterialSlots}。";
            if (clickable) facts += $"射线命中 {evidence.rayHits}/{evidence.rayCount}。";
            if (evidence.triangles > evidence.triangleBudget) return facts + "面数超标，工具禁止自动修复。";
            if (evidence.missingOrBrokenMaterialSlots > 0) return facts + "材质异常，工具禁止自动修复。";
            if (!clickable || evidence.Passes) return facts;
            if (!evidence.supportsBoxRepair) return facts + "几何或碰撞体配置不支持自动修复。";
            return facts + "几何适合补碰撞体。" +
                (allowRepair ? "用户已授权新建副本。" : "用户只允许检查，禁止新建副本。");
        }

        internal static UnityWebRequest CreateRequest(Inspection evidence, bool allowRepair, int port, string model)
        {
            if (port < 1 || port > 65535 || string.IsNullOrWhiteSpace(model))
                throw new ArgumentException("请填写有效的本地端口和模型 ID。");
            string facts = Facts(evidence, allowRepair);
            var payload = new Request
            {
                model = model.Trim(),
                messages = new[] { new Message("system", Rules), new Message("user", facts) }
            };
            const string format = @",""response_format"":{""type"":""json_schema"",""json_schema"":{
                ""name"":""meshguard_decision"",""strict"":true,""schema"":{
                    ""type"":""object"",""properties"":{
                        ""action"":{""type"":""string"",""enum"":[""pass"",""repair_box"",""hold""]},
                        ""reason"":{""type"":""string""}},
                    ""required"":[""action"",""reason""],""additionalProperties"":false}}},
                ""chat_template_kwargs"":{""enable_thinking"":false}}";
            string json = JsonUtility.ToJson(payload);
            json = json.Substring(0, json.Length - 1) + format;
            var request = new UnityWebRequest($"http://127.0.0.1:{port}/v1/chat/completions", "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json)),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = 60,
                redirectLimit = 0
            };
            request.SetRequestHeader("Content-Type", "application/json");
            return request;
        }

        internal static Decision ReadDecision(UnityWebRequest request)
        {
            if (request.result == UnityWebRequest.Result.ConnectionError)
                throw new InvalidOperationException($"无法连接本地模型（端口 {request.uri.Port}）。请运行“工具/加载本地模型.bat”，等待就绪再重试。");
            if (request.result != UnityWebRequest.Result.Success)
                throw new InvalidOperationException($"本地模型请求失败（HTTP {request.responseCode}）。请检查模型 ID 和服务是否支持结构化输出。");
            var choices = JsonUtility.FromJson<Response>(request.downloadHandler.text)?.choices;
            var content = choices?.Length > 0 ? choices[0].message?.content : null;
            if (string.IsNullOrWhiteSpace(content))
                throw new InvalidOperationException("本地模型未返回可用的质检决策。");
            var decision = JsonUtility.FromJson<Decision>(content);
            if (decision == null || string.IsNullOrWhiteSpace(decision.reason) || decision.reason.Length > 500 ||
                (decision.action != "pass" && decision.action != "repair_box" && decision.action != "hold"))
                throw new InvalidOperationException("本地模型返回的质检决策格式无效。");
            return decision;
        }

        public static void RunSmoke()
        {
            MeshGuardWindow.Open();
            var window = EditorWindow.GetWindow<MeshGuardWindow>();
            var run = window.StartModelCheck(MeshGuardDemo.Load(), AssetUse.Clickable, 2000, true);
            double deadline = EditorApplication.timeSinceStartup + 90;
            EditorApplication.update += CheckResult;
            void CheckResult()
            {
                if (!run.finalized && EditorApplication.timeSinceStartup < deadline) return;
                EditorApplication.update -= CheckResult;
                int exit = 1;
                try
                {
                    if (!run.finalized || !run.advisorAgrees || run.status != "repaired" || run.after.rayHits != 3)
                        throw new InvalidOperationException($"模型闭环未达到预期。{run.summary}");
                    string output = Environment.GetEnvironmentVariable("MESHGUARD_TEST_RESULT");
                    if (!string.IsNullOrEmpty(output)) File.WriteAllText(output, JsonUtility.ToJson(run, true));
                    Debug.Log("MESHGUARD_MODEL_PASS " + run.decision.action + " 0/3 -> 3/3");
                    exit = 0;
                }
                catch (Exception ex) { Debug.LogException(ex); }
                finally
                {
                    window.Close();
                    EditorApplication.Exit(exit);
                }
            }
        }
    }
}
