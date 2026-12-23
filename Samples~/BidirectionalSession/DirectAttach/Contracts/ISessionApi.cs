using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport;

namespace VoyageForge.Rpc.Samples.Contracts
{
    /// <summary>
    /// 双方共享的协议声明；接收端的 SessionController 实现此接口。
    /// </summary>
    [RpcInterface("Session")]
    public partial interface ISessionApi
    {
        Task<string> WhoAmIAsync();
        Task<string> LoginAsync(string userId, string token, CancellationToken ct);
    }
}
