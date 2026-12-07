using System;
using System.Threading;
using UnityEditor;

namespace SHIKI.AvatarOptimization.UI
{
    public sealed class PreviewTaskScheduler : IDisposable
    {
        private readonly double debounceSeconds;
        private CancellationTokenSource cts;
        private double deadline;
        private bool queued;
        private Action<CancellationToken> pendingAction;

        public PreviewTaskScheduler(double debounceSeconds = 0.25)
        {
            this.debounceSeconds = debounceSeconds;
        }

        public void Schedule(Action<CancellationToken> action)
        {
            Cancel();
            cts = new CancellationTokenSource();
            pendingAction = action;
            deadline = EditorApplication.timeSinceStartup + debounceSeconds;
            if (!queued)
            {
                queued = true;
                EditorApplication.update += Tick;
            }
        }

        public void Cancel()
        {
            if (cts != null)
            {
                cts.Cancel();
                cts.Dispose();
                cts = null;
            }
            pendingAction = null;
        }

        private void Tick()
        {
            if (EditorApplication.timeSinceStartup < deadline) return;
            EditorApplication.update -= Tick;
            queued = false;
            var action = pendingAction;
            var token = cts?.Token ?? CancellationToken.None;
            pendingAction = null;
            if (action != null && !token.IsCancellationRequested)
                action(token);
        }

        public void Dispose()
        {
            EditorApplication.update -= Tick;
            queued = false;
            Cancel();
        }
    }
}
