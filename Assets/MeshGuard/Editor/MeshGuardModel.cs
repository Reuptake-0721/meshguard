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
            "你是Unity静态道具质检智能体。根据检查证据自主选择动作并用一句中文给出理由。" +
            "用途为展示时无需碰撞体；用途为可点击时须三条射线都命中。" +
            "没有超预算或缺材质，且符合用途，则选pass。" +
            "可点击未全命中，且无超预算和缺材质、可安全补盒形碰撞体、用户允许生成副本时，选repair_box。" +
            "其他情况选hold。reason结合可核对的证据。只返回JSON。";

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

        internal static UnityWebRequest CreateRequest(Inspection evidence, bool allowRepair, int port, string model)
        {
            if (port < 1 || port > 65535 || string.IsNullOrWhiteSpace(model))
                throw new ArgumentException("请填写有效的本地端口和模型 ID。");
            string use = evidence.use == AssetUse.Clickable ? "可点击" : "展示";
            string facts =
                $"用途={use}，三角面数={evidence.triangles}，预算={evidence.triangleBudget}，" +
                $"未正确关联的材质槽={evidence.missingOrBrokenMaterialSlots}，" +
                $"射线命中={evidence.rayHits}/{evidence.rayCount}，" +
                $"可安全补盒形碰撞体={evidence.supportsBoxRepair}，" +
                $"用户允许生成副本={allowRepair}。";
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
            if (request.result != UnityWebRequest.Result.Success)
                throw new InvalidOperationException($"本地模型请求失败（{request.error}）。请检查 LM Studio 服务和模型 ID。");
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
            MeshGuardDemo.Load();
            var before = MeshGuardInspection.Inspect(MeshGuardDemo.Box, AssetUse.Clickable, 2000);
            var request = CreateRequest(before, true, DefaultPort, DefaultModel);
            request.SendWebRequest().completed += _ =>
            {
                int exit = 1;
                try
                {
                    var run = MeshGuardAgent.Execute(before, ReadDecision(request), true, "本地 AI · " + DefaultModel);
                    if (run.status != "repaired" || run.after.rayHits != 3)
                        throw new InvalidOperationException($"模型闭环未达到预期，建议为 {run.decision.action}。");
                    string output = Environment.GetEnvironmentVariable("MESHGUARD_TEST_RESULT");
                    if (!string.IsNullOrEmpty(output)) File.WriteAllText(output, JsonUtility.ToJson(run, true));
                    Debug.Log("MESHGUARD_MODEL_PASS " + run.decision.action + " 0/3 -> 3/3");
                    exit = 0;
                }
                catch (Exception ex) { Debug.LogException(ex); }
                finally
                {
                    request.Dispose();
                    EditorApplication.Exit(exit);
                }
            };
        }
    }
}
