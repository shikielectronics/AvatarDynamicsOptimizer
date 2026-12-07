using System;
using System.IO;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Pipeline
{
    public sealed class OptimizationTransaction : IDisposable
    {
        public GameObject WorkingRoot { get; private set; }
        public string OutputFolder { get; }
        public bool IsCopyMode { get; }
        public bool Committed { get; private set; }

        private OptimizationTransaction(GameObject workingRoot, string outputFolder, bool isCopyMode)
        {
            WorkingRoot = workingRoot;
            OutputFolder = outputFolder;
            IsCopyMode = isCopyMode;
        }

        public static OptimizationTransaction BeginCopy(GameObject source, string outputRootFolder, string suffix = "_Optimized")
        {
            if (!source) throw new ArgumentNullException(nameof(source));
            if (string.IsNullOrEmpty(outputRootFolder) || !outputRootFolder.StartsWith("Assets/", StringComparison.Ordinal) ||
                outputRootFolder.Contains(".."))
                throw new ArgumentException("Output folder must be inside Assets/.");

            string folder = outputRootFolder.TrimEnd('/') + "/" +
                            DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" +
                            Guid.NewGuid().ToString("N").Substring(0, 8);
            EnsureFolder(folder);
            var copy = UnityEngine.Object.Instantiate(source);
            copy.name = source.name + suffix;
            return new OptimizationTransaction(copy, folder, true);
        }

        public static OptimizationTransaction BeginInPlace(GameObject workingCopy)
        {
            if (!workingCopy) throw new ArgumentNullException(nameof(workingCopy));
            return new OptimizationTransaction(workingCopy, null, false);
        }

        public void Commit()
        {
            Committed = true;
        }

        public void Dispose()
        {
            if (Committed || !IsCopyMode) return;
            if (WorkingRoot)
            {
                UnityEngine.Object.DestroyImmediate(WorkingRoot);
                WorkingRoot = null;
            }
            if (!string.IsNullOrEmpty(OutputFolder) && AssetDatabase.IsValidFolder(OutputFolder))
            {
                AssetDatabase.DeleteAsset(OutputFolder);
            }
        }

        private static void EnsureFolder(string folder)
        {
            var parts = folder.Split('/');
            string current = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                    AssetDatabase.CreateFolder(current, parts[i]);
                current = next;
            }
        }
    }
}
