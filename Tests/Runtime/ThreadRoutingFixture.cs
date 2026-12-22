using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Tests
{
    [RpcInterface]
    public partial interface IQuickPingApi
    {
        Task<int> PingAsync();
        Task FlushAsync(CancellationToken ct = default);
    }

    public sealed partial class QuickPingController : RpcControllerBase, IQuickPingApi
    {
        public Task<int> PingAsync() => Task.FromResult(42);
        public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    }

    [RpcInterface("ThreadProbe")]
    public partial interface IThreadProbeApi
    {
        [RpcMethod(RunOnMainThread = true)]
        Task<string> EchoAsync(string value);
        Task<int> ThreadAsync();
    }

    [RpcInterface("ThreadProbe")]
    public partial interface IMismatchedProbeApi
    {
        // 协议名和参数完全相同，仅返回类型不同。
        [RpcMethod("EchoAsync")]
        Task<int> WrongResultAsync(string value);
    }

    public sealed partial class ThreadProbeController : RpcControllerBase, IThreadProbeApi
    {
        public Task<string> EchoAsync(string value) =>
            Task.FromResult(value + Thread.CurrentThread.ManagedThreadId);

        public Task<int> ThreadAsync() => Task.FromResult(Thread.CurrentThread.ManagedThreadId);
    }

    [RpcInterface("AllForeground")]
    public partial interface IForegroundApi
    {
        Task<int> FrameAsync();
        Task<int> ThreadAsync();
    }

    [RpcInterface("ThreadInfo")]
    public partial interface IThreadInfoApi
    {
        Task<int> ThreadAsync();
    }

    public sealed partial class ForegroundProbeController : MainThreadRpcControllerBase, IForegroundApi, IThreadInfoApi
    {
        public Task<int> FrameAsync() => Task.FromResult(UnityEngine.Time.frameCount);

        Task<int> IThreadInfoApi.ThreadAsync() => Task.FromResult(-1);

        public Task<int> ThreadAsync() => Task.FromResult(Thread.CurrentThread.ManagedThreadId);
    }

    [RpcControllerBinding(typeof(ThreadProbeController))]
    [RpcControllerBinding(typeof(ForegroundProbeController))]
    public sealed partial class RoutingServerSession : Session { }

    [RpcApi(typeof(IThreadProbeApi))]
    [RpcApi(typeof(IMismatchedProbeApi))]
    [RpcApi(typeof(IThreadInfoApi))]
    public sealed partial class RoutingClientSession : Session { }
}
