using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace VoyageForge.Rpc.CodeGen
{
    public sealed partial class RpcPartialEmitter
    {
        // 约定只影响快捷入口。显式 Session、工厂和多协议 Controller 仍按原来的方式使用。
        private string GenerateEntryPoint()
        {
            code.Clear();
            if (owner.TypeKind == TypeKind.Interface && owner.Name.StartsWith("I", StringComparison.Ordinal)
                && owner.Name.EndsWith("Api", StringComparison.Ordinal) && owner.Name.Length > 4)
            {
                string client = owner.Name.Substring(1, owner.Name.Length - 4) + "Client";
                if (Available(client)) EmitClient(client);
            }
            else if (Derives(owner, ControllerBase) && owner.Name.EndsWith("Controller", StringComparison.Ordinal)
                && owner.Name.Length > 10 && owner.InstanceConstructors.Any(c => c.Parameters.Length == 0 &&
                    (c.DeclaredAccessibility == Accessibility.Public || c.DeclaredAccessibility == Accessibility.Internal)))
            {
                var apis = owner.AllInterfaces.Where(i => Attribute(i, ContractAttr) != null).ToArray();
                string server = owner.Name.Substring(0, owner.Name.Length - 10) + "Server";
                if (apis.Length == 1 && Available(server)) EmitServer(server, apis[0]);
            }
            return code.ToString();
        }

        private bool Available(string name) => SyntaxFacts.IsValidIdentifier(name)
            && !owner.ContainingNamespace.GetMembers(name).Any();

        private void EmitClient(string client)
        {
            var calls = Calls(owner);
            var session = model.Compilation.GetTypeByMetadataName("VoyageForge.Rpc.Transport.Session")!;
            // 保留声明了同名业务方法的契约，避免快捷入口遮蔽会话自身的关闭或连接操作。
            if (calls.Any(c => c.Method.Name == client || c.Method.Name == "ConnectAsync" ||
                session.GetMembers(c.Method.Name).Any())) return;

            Line($"public sealed class {client} : {Transport}Session, {Id(owner.Name)} {{");
            Line($"public {client}() : base(null) {{ RegisterRemote<{Id(owner.Name)}>(this); }}");
            Line($"public override string SessionKind => {Lit(ControllerName(owner))};");
            Line($"public static global::System.Threading.Tasks.Task<{client}> ConnectAsync(int port, global::System.Threading.CancellationToken ct = default) =>");
            Line($"{Transport}Tcp.TcpSessionExtensions.ConnectAsync<{client}>(port, ct);");
            foreach (var call in calls) EmitCall(call, "this");
            Line("}");
        }

        private void EmitServer(string server, INamedTypeSymbol contract)
        {
            string access = owner.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
            Line($"{access} static class {server} {{");
            Line($"public static {Transport}Tcp.TcpServer Start(int port) =>");
            Line($"{Transport}Tcp.TcpServer.Start(port, {Lit(ControllerName(contract))}, registry =>");
            Line($"{Id(owner.Name)}.RegisterRpc(registry, () => new {Id(owner.Name)}()));");
            Line("}");
        }
    }
}
