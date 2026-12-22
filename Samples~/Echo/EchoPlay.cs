#if UNITY_EDITOR
using System;
using UnityEngine;

namespace VoyageForge.Rpc.Samples.Echo
{
    // 仅导入此示例后生效。无需新建场景或挂载组件。
    internal static class EchoPlay
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static async void Run()
        {
            try { Debug.Log("RPC Echo → " + await EchoDemo.RunAsync()); }
            catch (Exception error) { Debug.LogException(error); }
        }
    }
}
#endif
