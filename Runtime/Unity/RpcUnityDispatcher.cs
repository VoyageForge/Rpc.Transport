using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using VoyageForge.Rpc.Transport.Tcp;
#if UNITY_EDITOR
using UnityEditor;
#endif

// 纯客户端可能只引用通讯核心。让 UnityLinker 扫描本程序集中的启动回调。
[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace VoyageForge.Rpc.Transport.Unity
{
    /// <summary>管理组件本次启用期间的 TCP 端点，在 Unity 主线程派发网络事件。</summary>
    [DefaultExecutionOrder(-1000)]
    [DisallowMultipleComponent]
    public sealed class RpcUnityDispatcher : MonoBehaviour
    {
        /// <summary>本组件生命周期内创建、需要在禁用或退出时统一释放的端点集合。</summary>
        private readonly RpcLifetimeRegistry registry = new RpcLifetimeRegistry();

        /// <summary>每帧最多派发的回调条数，避免一帧内堆积大量网络事件造成卡顿。</summary>
        [SerializeField, Min(1), Tooltip("每帧最多启动的网络事件与主线程 RPC 调用数")]
        private int maxDispatchPerFrame = 32;

        /// <summary>等待主线程执行的回调队列：网络事件与标记 RunOnMainThread 的 RPC 调用共用。</summary>
        private readonly Queue<Action> queue = new Queue<Action>();

        /// <summary>是否接收新回调；组件禁用或退出时置 false，防止关闭过程中再入队。</summary>
        private bool accepting;

        /// <summary>首次接入端点时创建的主线程派发器。</summary>
        private static RpcUnityDispatcher instance;

        /// <summary>应用是否正在退出；退出后拒绝创建端点，避免退出阶段再分配网络资源。</summary>
        private static bool quitting;

        /// <summary>在播放期间按需创建，无需在场景或预制体中预先挂载。</summary>
        public static RpcUnityDispatcher Instance
        {
            get
            {
                if (!Application.isPlaying || quitting)
                    throw new InvalidOperationException("RPC 单例只在播放期间可用。");
                if (instance == null)
                    instance = new GameObject(nameof(RpcUnityDispatcher)).AddComponent<RpcUnityDispatcher>();
                return instance;
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetQuitFlag()
        {
            quitting = false;
            RpcEventQueue.AttachHost = (endpoint, events) =>
            {
                if (Application.isPlaying) Instance.Attach(endpoint, events);
            };
        }

        private void Awake()
        {
            if (instance != null && instance != this)
            {
                enabled = false;
                Destroy(this);
                return;
            }
            instance = this;
            DontDestroyOnLoad(gameObject);
        }

        /// <summary>连接在主线程接入派发器，退出播放或脚本重载时统一释放。</summary>
        internal void Attach(IDisposable endpoint, RpcEventQueue events)
        {
            if (!isActiveAndEnabled || quitting) throw new InvalidOperationException("RPC 派发器已关闭。");
            events.PostToHost = Post;
            events.DispatchOnMainThread = EnqueueRpcAsync;
            registry.Register(endpoint);
            events.Released += registry.Unregister;
        }

        /// <summary>接收线程只提交就绪事件。禁用后停止接收，端点关闭会取消待执行请求。</summary>
        private void Post(Action action)
        {
            lock (queue)
            {
                if (accepting) queue.Enqueue(action);
            }
        }

        /// <summary>排队时 DTO 已在接收线程解码。任务在 Controller 完成后把结果传回原调用。</summary>
        private async Task<byte[]> EnqueueRpcAsync(Func<Task<byte[]>> invoke, CancellationToken token)
        {
            var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            // 取消与出队竞争启动权。已启动的业务通过同一个令牌协作结束。
            int claimed = 0;
            using var cancel = token.Register(() =>
            {
                if (Interlocked.Exchange(ref claimed, 1) == 0) completion.TrySetCanceled();
            });
            async void StartCall()
            {
                if (Interlocked.Exchange(ref claimed, 1) != 0) return;
                try
                {
                    token.ThrowIfCancellationRequested();
                    completion.TrySetResult(await invoke().ConfigureAwait(false));
                }
                catch (OperationCanceledException) { completion.TrySetCanceled(); }
                catch (Exception error) { completion.TrySetException(error); }
            }

            lock (queue)
            {
                token.ThrowIfCancellationRequested();
                if (!accepting) throw new OperationCanceledException();
                if (queue.Count >= 1024) throw new InvalidOperationException("RPC 主线程队列已满。");
                queue.Enqueue(StartCall);
            }
            return await completion.Task.ConfigureAwait(false);
        }

        /// <summary>按 Inspector 配置的预算交付 FIFO 队列中的事件，在锁外启动业务代码。</summary>
        private void Update()
        {
            int budget = Math.Max(1, maxDispatchPerFrame);
            while (budget-- > 0)
            {
                Action next;
                lock (queue)
                {
                    if (queue.Count == 0) break;
                    next = queue.Dequeue();
                }
                try { next(); }
                catch (Exception error) { Debug.LogException(error); }
            }
        }


        /// <summary>开始一次新的组件生命周期，注册退出播放、脚本重载和编辑器退出通知。</summary>
        private void OnEnable()
        {
            lock (queue) accepting = true;
            registry.Enable();
#if UNITY_EDITOR
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            EditorApplication.quitting += Shutdown;
#endif
        }

#if UNITY_EDITOR
        /// <summary>在编辑器离开播放模式时立即释放端口。</summary>
        private void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingPlayMode) OnApplicationQuit();
        }
#endif
        /// <summary>应用退出时关闭所有套接字。</summary>
        private void OnApplicationQuit()
        {
            if (instance == this) quitting = true;
            Shutdown();
        }

        /// <summary>组件销毁时兜底清理。</summary>
        private void OnDestroy()
        {
            Shutdown();
            if (instance == this) instance = null;
        }

        /// <summary>组件禁用时结束本次网络生命周期。</summary>
        private void OnDisable() => Shutdown();

        /// <summary>阻止新连接、移除编辑器静态订阅，同步释放端点。多个退出通知可重复进入。</summary>
        private void Shutdown()
        {
#if UNITY_EDITOR
            AssemblyReloadEvents.beforeAssemblyReload -= Shutdown;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            EditorApplication.quitting -= Shutdown;
#endif
            lock (queue)
            {
                accepting = false;
                queue.Clear();
            }
            registry.Shutdown();
        }
    }
}
