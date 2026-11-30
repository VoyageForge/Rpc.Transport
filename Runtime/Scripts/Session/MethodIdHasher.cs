using System;
using System.Collections.Generic;
using System.Text;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>
    /// RPC MethodId v3：FNV-1a 64。
    /// Key = v3 + U+001F + ControllerName + U+001F + MethodName + U+001F +
    /// 参数类型规范名（按声明顺序，以 U+001E 分隔）+ U+001F + 声明返回类型的规范名。
    /// 参数与返回类型的规范名由 Source Generator 使用 Roslyn FullyQualifiedFormat 生成，并忽略可空引用类型注解。
    /// 返回类型保留完整的异步类型及其泛型参数。
    /// </summary>
    public static class MethodIdHasher
    {
        /// <summary>FNV-1a 64 的初始偏置基值。</summary>
        private const ulong OffsetBasis = 14695981039346656037UL;

        /// <summary>FNV-1a 64 的质数乘子。</summary>
        private const ulong Prime = 1099511628211UL;

        /// <summary>按协议约定计算 MethodId。</summary>
        /// <param name="controllerName">RpcContract / RpcController 声明的协议名称。</param>
        /// <param name="methodName">协议方法名称。</param>
        /// <param name="parameterTypeNames">业务参数的规范类型名，按声明顺序传入，不包含 CancellationToken。</param>
        /// <param name="returnTypeName">声明返回类型的规范名，例如 global::System.Threading.Tasks.Task&lt;string&gt;。</param>
        /// <returns>FNV-1a 64 位 MethodId。</returns>
        public static ulong Compute(string controllerName, string methodName, IReadOnlyList<string> parameterTypeNames, string returnTypeName)
        {
            if (string.IsNullOrWhiteSpace(controllerName)) throw new ArgumentException("ControllerName 不能为空。", nameof(controllerName));
            if (string.IsNullOrWhiteSpace(methodName)) throw new ArgumentException("MethodName 不能为空。", nameof(methodName));

            if (string.IsNullOrWhiteSpace(returnTypeName)) throw new ArgumentException("返回类型不能为空。", nameof(returnTypeName));

            StringBuilder key = new StringBuilder("v3\u001F");
            key.Append(controllerName).Append('\u001F').Append(methodName).Append('\u001F');
            if (parameterTypeNames != null)
            {
                for (int i = 0; i < parameterTypeNames.Count; i++)
                {
                    if (i > 0) key.Append('\u001E');
                    key.Append(parameterTypeNames[i] ?? string.Empty);
                }
            }

            key.Append('\u001F').Append(returnTypeName);
            byte[] bytes = Encoding.UTF8.GetBytes(key.ToString());
            ulong hash = OffsetBasis;
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash = unchecked(hash * Prime);
            }
            return hash;
        }
    }
}
