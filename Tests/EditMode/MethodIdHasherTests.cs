using NUnit.Framework;
using VoyageForge.Rpc.Transport;

namespace VoyageForge.Rpc.Transport.Tests
{
    public sealed class MethodIdHasherTests
    {
        [Test]
        public void 相同协议签名生成相同MethodId()
        {
            const string taskOfString = "global::System.Threading.Tasks.Task<string>";
            ulong first = MethodIdHasher.Compute("Session", "Connect", new[] { "string", "string" }, taskOfString);
            ulong second = MethodIdHasher.Compute("Session", "Connect", new[] { "string", "string" }, taskOfString);
            Assert.AreEqual(first, second);
            Assert.AreNotEqual(first, MethodIdHasher.Compute("Session", "Connect", new[] { "string", "string" }, "global::Cysharp.Threading.Tasks.UniTask<string>"));
            Assert.AreNotEqual(first, MethodIdHasher.Compute("Session", "Connect", new[] { "string", "string" }, "global::System.Threading.Tasks.Task<int>"));
            Assert.AreNotEqual(first, MethodIdHasher.Compute("Session", "Connect", new[] { "string", "string" }, "global::System.Threading.Tasks.Task"));
            Assert.AreNotEqual(first, MethodIdHasher.Compute("Session", "Connect", new[] { "string" }, taskOfString));
            Assert.AreNotEqual(first, MethodIdHasher.Compute("Session", "Connect", new[] { "string", "int" }, taskOfString));
        }
    }
}
