using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Tests
{
    [RpcContract("ThreadProbe")]
    public partial interface IThreadProbeApi
    {
        Task<string> EchoAsync(string value);
        Task<int> ThreadAsync();

        // 协议名和参数完全相同，仅返回类型不同。
        [RpcMethod("EchoAsync")]
        Task<int> WrongResultAsync(string value);
    }

    [RpcController("ThreadProbe")]
    public sealed partial class ThreadProbeController : RpcControllerBase
    {
        [RpcMethod(RunOnMainThread = true)]
        public Task<string> EchoAsync(string value) =>
            Task.FromResult(value + Thread.CurrentThread.ManagedThreadId);

        [RpcMethod]
        public Task<int> ThreadAsync() => Task.FromResult(Thread.CurrentThread.ManagedThreadId);
    }

    [RpcController("AllForeground", RunOnMainThread = true)]
    public sealed partial class ForegroundProbeController : RpcControllerBase
    {
        [RpcMethod]
        public Task<int> FrameAsync() => Task.FromResult(UnityEngine.Time.frameCount);

        [RpcMethod(RunOnMainThread = false)]
        public Task<int> ThreadAsync() => Task.FromResult(Thread.CurrentThread.ManagedThreadId);
    }

    [RpcControllerBinding(typeof(ThreadProbeController))]
    [RpcControllerBinding(typeof(ForegroundProbeController))]
    public sealed partial class RoutingServerSession : Session { }

    [RpcApi(typeof(IThreadProbeApi))]
    public sealed partial class RoutingClientSession : Session { }
}
