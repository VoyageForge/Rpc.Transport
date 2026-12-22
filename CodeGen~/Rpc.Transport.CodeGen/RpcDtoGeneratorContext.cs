using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MemoryPack.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace VoyageForge.Rpc.CodeGen
{
    /// <summary>
    /// <see cref="IGeneratorContext"/> 的实现：把 MemoryPack Emitter 需要的运行环境信息
    /// 适配到本生成器上。
    /// </summary>
    public sealed class RpcDtoGeneratorContext : IGeneratorContext
    {
        private readonly List<Diagnostic> diagnostics = new List<Diagnostic>();

        public RpcDtoGeneratorContext(CancellationToken cancellationToken, CSharpParseOptions options)
        {
            CancellationToken = cancellationToken;
            LanguageVersion = options.LanguageVersion;
            // 读取被编译的业务程序集，而非运行分析器的 SDK。
            var symbols = options.PreprocessorSymbolNames;
            IsNet7OrGreater = symbols.Contains("NET7_0_OR_GREATER");
            IsNet10OrGreater = symbols.Contains("NET10_0_OR_GREATER");
            IsUnityCompilation = symbols.Contains("UNITY_5_3_OR_NEWER");
        }

        public CancellationToken CancellationToken { get; }
        public LanguageVersion LanguageVersion { get; }
        public bool IsNet7OrGreater { get; }
        public bool IsNet10OrGreater { get; }
        public bool IsForUnity => false;
        public bool IsUnityCompilation { get; }

        /// <summary>收集到的诊断（调用方负责上报）。</summary>
        public IReadOnlyList<Diagnostic> Diagnostics => diagnostics;

        /// <inheritdoc />
        public void ReportDiagnostic(Diagnostic diagnostic)
        {
            diagnostics.Add(diagnostic);
        }

        /// <summary>
        /// 接口要求实现，但实际不会被调用：MemoryPack 的 <c>TypeMeta.Emit()</c>
        /// 只往传入的 StringBuilder 里写代码，不发源。
        /// </summary>
        public void AddSource(string hintName, string source)
        {
            // TypeMeta.Emit 将 formatter 写入调用方传入的 StringBuilder。
        }
    }
}
