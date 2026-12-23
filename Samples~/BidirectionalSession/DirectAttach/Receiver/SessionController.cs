using System;
using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Samples.Contracts;
using VoyageForge.Rpc.Transport;

namespace VoyageForge.Rpc.Samples.Receiver
{
    /// <summary>被调用方实现共享的 ISessionApi，由生成器登记接口方法。</summary>
    public partial class SessionController : RpcControllerBase, ISessionApi
    {
        /// <summary>方法名、参数类型及顺序与远端契约对应；参数名称可以不同。</summary>
        public Task<string> WhoAmIAsync()
        {
            if (Session.Blackboard.TryGetValue("User", out object user) && user is string account)
                return Task.FromResult(account);
            throw new InvalidOperationException("请先登录。");
        }

        public Task<string> LoginAsync(string account, string credential, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            // 鉴权完全由业务实现决定。示例只展示从当前 Session 的 Blackboard 读取应用回调。
            if (!Session.Blackboard.TryGetValue("Authenticate", out object callback) ||
                !(callback is Func<string, string, bool> authenticate) || !authenticate(account, credential))
                throw new InvalidOperationException("身份验证失败。");

            Session.Blackboard["User"] = account;
            return Task.FromResult("Connected: " + account);
        }
    }
}
