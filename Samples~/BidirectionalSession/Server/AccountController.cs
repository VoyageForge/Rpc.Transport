using System;
using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Server
{
    [RpcController("Account")]
    public partial class AccountController : RpcControllerBase
    {
        [RpcMethod]
        public async Task LoginAsync(string user, string password, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (user != "demo" || password != "sample")
                throw new InvalidOperationException("示例账号或密码错误。");

            Session.Blackboard["User"] = user;
            // 验证成功后才回调客户端。欢迎调用完成后，原登录请求才返回。
            await Session.Remote<INotificationApi>().WelcomeAsync("欢迎 " + user, ct).ConfigureAwait(false);
        }

        [RpcMethod]
        public Task<string> GetProfileAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!Session.Blackboard.TryGetValue("User", out object user) || !(user is string account))
                throw new InvalidOperationException("请先登录。");
            return Task.FromResult(account);
        }
    }
}