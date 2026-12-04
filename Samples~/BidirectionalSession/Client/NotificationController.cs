using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Client
{
    public partial class NotificationController : RpcControllerBase, INotificationApi
    {
        public Task WelcomeAsync(string message, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Session.Blackboard["Welcome"] = message;
            return Task.CompletedTask;
        }

        // 本地读取，不暴露为远端方法。
        public string ReadWelcome() => (string)Session.Blackboard["Welcome"];
    }
}
