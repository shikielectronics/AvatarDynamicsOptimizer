using System;
using System.Collections.Generic;
using System.Globalization;

namespace SHIKI.AvatarOptimization
{
    [Serializable]
    public sealed class OptimizationFinding
    {
        public OptimizationSeverity severity;
        public string code = "";
        public string path = "";
        public string message = "";
        public string[] messageArgs;

        public OptimizationFinding() { }

        public OptimizationFinding(OptimizationSeverity severity, string code, string path, string message)
        {
            this.severity = severity;
            this.code = code ?? "";
            this.path = path ?? "";
            this.message = message ?? "";
        }
    }

    [Serializable]
    public sealed class AvatarMetricsSnapshot
    {
        public string avatarName = "";
        public long triangles;
        public int vertices;
        public int renderers;
        public int skinnedMeshRenderers;
        public int meshRenderers;
        public int materials;
        public int materialSlots;
        public int bones;
        public int blendShapes;
        public int physBones;
        public int colliders;
        public int affectedTransforms;
        public long textureBytesEstimate;
    }

    [Serializable]
    public sealed class PassExecutionRecord
    {
        public string passName = "";
        public bool executed;
        public bool rolledBack;
        public double durationMs;
        public long trianglesDelta;
        public int bonesDelta;
        public string note = "";
    }

    [Serializable]
    public sealed class OptimizationReport
    {
        public string avatarName = "";
        public AvatarMetricsSnapshot before = new AvatarMetricsSnapshot();
        public AvatarMetricsSnapshot after = new AvatarMetricsSnapshot();
        public List<PassExecutionRecord> passes = new List<PassExecutionRecord>();
        public List<OptimizationFinding> findings = new List<OptimizationFinding>();

        public bool HasErrors => findings.Exists(x => x != null && x.severity == OptimizationSeverity.Error);

        public void Add(OptimizationSeverity severity, string code, string path, string message)
        {
            findings.Add(new OptimizationFinding(severity, code, path, message));
        }

        public void Add(OptimizationSeverity severity, string code, string path, string message, params object[] args)
        {
            var finding = new OptimizationFinding(severity, code, path, message);
            if (args != null && args.Length > 0)
            {
                finding.messageArgs = new string[args.Length];
                for (int i = 0; i < args.Length; i++)
                    finding.messageArgs[i] = Convert.ToString(args[i], CultureInfo.InvariantCulture) ?? "";
            }
            findings.Add(finding);
        }
    }
}
