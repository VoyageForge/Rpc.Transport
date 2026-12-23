using System;
using System.Threading;
using UnityEngine;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession
{
    /// <summary>可选的一次性演示。在任意场景挂载这个组件即可输出登录结果。</summary>
    public sealed class BidirectionalSessionSampleRunner : MonoBehaviour
    {
        private CancellationTokenSource current;

        private async void OnEnable()
        {
            using var run = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            current = run;
            try
            {
                var results = await BidirectionalSessionSample.RunAsync(run.Token);
                if (current != run) return;
                foreach (var result in results) Debug.Log("[BidirectionalSessionSample] " + result);
            }
            catch (OperationCanceledException)
            {
                if (current == run) Debug.LogWarning("双向会话示例超时。");
            }
            catch (Exception error)
            {
                if (current == run) Debug.LogException(error);
            }
            finally
            {
                if (current == run) current = null;
            }
        }

        private void OnDisable()
        {
            var run = current;
            current = null;
            run?.Cancel();
        }
    }
}
