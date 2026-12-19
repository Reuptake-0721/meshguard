using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace MoJianGuan
{
    internal enum MeshGuardTool
    {
        SourceBefore, Load, Preview, Triangles, Materials, Rays, Visual, Advisor,
        RepairBox, SaveCopy, VerifyCopy, Optimize, SaveOriginal, SourceAfter, DependencyAfter, MeshReferences
    }

    [Serializable]
    public sealed class InspectionStep
    {
        public string id;
        public string name;
        public string status = "not_run";
        public long elapsedMilliseconds;
        public string summary;
        public bool required;

        internal string Label
        {
            get
            {
                switch (status)
                {
                    case "completed": return "已完成";
                    case "running": return "执行中";
                    case "failed": return "失败";
                    case "timeout": return "超时";
                    case "forbidden": return "禁止执行";
                    case "not_run": return "未运行";
                    default: return "未确认";
                }
            }
        }

        internal bool NeedsAttention => status != "completed" && status != "running" &&
            (required || status != "not_run");
    }

    [Serializable]
    public sealed class SourceIntegrity
    {
        public string state = "unverified";
        public string beforeSha256;
        public string afterSha256;
    }

    internal sealed class MeshGuardToolRunner
    {
        // This is the only default permission set. An unrecognized tool can never execute.
        internal static bool IsAllowed(MeshGuardTool tool, bool allowRepair)
        {
            switch (tool)
            {
                case MeshGuardTool.SourceBefore:
                case MeshGuardTool.SourceAfter:
                case MeshGuardTool.DependencyAfter:
                case MeshGuardTool.Load:
                case MeshGuardTool.Preview:
                case MeshGuardTool.MeshReferences:
                case MeshGuardTool.Triangles:
                case MeshGuardTool.Materials:
                case MeshGuardTool.Rays:
                case MeshGuardTool.Visual:
                case MeshGuardTool.Advisor:
                    return true;
                case MeshGuardTool.RepairBox:
                case MeshGuardTool.SaveCopy:
                case MeshGuardTool.VerifyCopy:
                    return allowRepair;
                default:
                    return false;
            }
        }

        private readonly List<InspectionStep> steps = new List<InspectionStep>();
        private readonly Func<MeshGuardTool, TimeSpan> timeLimit;
        internal bool AllowsRepair { get; }
        internal InspectionStep[] Steps => steps.ToArray();
        internal bool HasIncomplete => steps.Any(s => s.status != "completed" &&
            (s.required || s.status != "not_run"));

        internal MeshGuardToolRunner(bool allowRepair, Func<MeshGuardTool, TimeSpan> timeLimit = null)
        {
            AllowsRepair = allowRepair;
            this.timeLimit = timeLimit ?? DefaultTimeLimit;
        }

        internal void Plan(MeshGuardTool tool, bool required, string summary = "尚未执行")
        {
            var step = Get(tool);
            step.required |= required;
            if (step.status == "not_run") step.summary = summary;
        }

        internal bool IsCompleted(MeshGuardTool tool) => Get(tool).status == "completed";

        internal bool TryRun<T>(MeshGuardTool tool, Func<T> action, Func<T, string> describe, out T value)
        {
            value = default;
            var clock = Start(tool);
            if (clock == null) return false;
            try
            {
                var candidate = action();
                if (!Finish(tool, clock, "completed", describe(candidate))) return false;
                value = candidate;
                return true;
            }
            catch (Exception ex)
            {
                Finish(tool, clock, ex is TimeoutException ? "timeout" : "failed", ex.Message);
                return false;
            }
        }

        internal Stopwatch Start(MeshGuardTool tool)
        {
            var step = Get(tool);
            if (step.status != "not_run") return null;
            if (!IsAllowed(tool, AllowsRepair))
            {
                Refuse(tool, AllowsRepair ? "未授予此工具的权限。" : "只读允许列表未授权此工具。");
                return null;
            }
            step.status = "running";
            step.summary = "正在执行";
            return Stopwatch.StartNew();
        }

        internal void Refuse(MeshGuardTool tool, string reason)
        {
            var step = Get(tool);
            if (step.status != "not_run") return;
            step.status = "forbidden";
            step.summary = reason;
        }

        internal void RecordFailure(MeshGuardTool tool, string reason)
        {
            var clock = Start(tool);
            if (clock != null) Finish(tool, clock, "failed", reason);
        }

        internal bool IsExpired(MeshGuardTool tool, Stopwatch clock) => clock.Elapsed >= timeLimit(tool);

        internal bool Finish(MeshGuardTool tool, Stopwatch clock, string status, string summary)
        {
            var step = Get(tool);
            if (step.status != "running") return false; // A late reply cannot change a terminal state.
            clock.Stop();
            step.elapsedMilliseconds = clock.ElapsedMilliseconds;
            if (IsExpired(tool, clock))
            {
                status = "timeout";
                summary = $"超过 {timeLimit(tool).TotalSeconds:g} 秒的执行时限，结果未采用。";
            }
            step.status = status;
            step.summary = string.IsNullOrWhiteSpace(summary) ? "工具未提供明细。" : summary;
            return status == "completed";
        }

        private InspectionStep Get(MeshGuardTool tool)
        {
            string id = tool.ToString();
            var step = steps.Find(s => s.id == id);
            if (step != null) return step;
            step = new InspectionStep { id = id, name = Name(tool), summary = "尚未执行" };
            steps.Add(step);
            return step;
        }

        private static TimeSpan DefaultTimeLimit(MeshGuardTool tool)
        {
            // Unity editor tools are synchronous on the main thread. A late result is discarded.
            // Explicitly authorized writes are synchronous transactions with cleanup on failure.
            if (tool == MeshGuardTool.SaveCopy) return TimeSpan.MaxValue;
            return TimeSpan.FromSeconds(tool == MeshGuardTool.Advisor ? 60 : 30);
        }

        private static string Name(MeshGuardTool tool)
        {
            switch (tool)
            {
                case MeshGuardTool.SourceBefore: return "核对原件 · 检查前";
                case MeshGuardTool.SourceAfter: return "核对原件 · 检查后";
                case MeshGuardTool.DependencyAfter: return "复核 Unity 依赖版本";
                case MeshGuardTool.Load: return "加载静态资产";
                case MeshGuardTool.Preview: return "隔离预览";
                case MeshGuardTool.MeshReferences: return "网格引用完整性";
                case MeshGuardTool.Triangles: return "三角面预算";
                case MeshGuardTool.Materials: return "材质槽关联";
                case MeshGuardTool.Rays: return "三方向点击射线";
                case MeshGuardTool.Visual: return "八视角视觉诊断";
                case MeshGuardTool.Advisor: return "读取本地 AI 建议";
                case MeshGuardTool.RepairBox: return "临时实例补碰撞体并预验";
                case MeshGuardTool.SaveCopy: return "保存修复副本";
                case MeshGuardTool.VerifyCopy: return "重载副本复验";
                case MeshGuardTool.Optimize: return "减面并生成副本";
                case MeshGuardTool.SaveOriginal: return "保存原件";
                default: return "未登记的工具";
            }
        }
    }
}
