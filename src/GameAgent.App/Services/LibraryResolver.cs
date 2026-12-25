using System.Reflection;
using System.Runtime.CompilerServices;

namespace GameAgent.App.Services;

/// <summary>
/// 发布目录经过 tools\TidyPublish 整理后，绝大多数托管程序集位于 exe 旁边的 lib\ 子目录，
/// 只有 GameAgent.dll、System.Private.CoreLib.dll、System.Runtime.dll 与原生运行库留在根目录。
/// .NET 宿主只会在 exe 所在目录解析运行时程序集，因此这里在最早时机注册 AssemblyResolve，
/// 把对 lib\ 下程序集的请求按文件名从该目录加载。
///
/// 约束：本类只能使用 System.Private.CoreLib 与 System.Runtime 中的类型（如 AppDomain、Assembly、File、
/// AppContext），保证在本程序集其它依赖（WinRT 投影、WinUI、System.Text.Json 等）被请求之前就能完成注册。
/// </summary>
internal static class LibraryResolver
{
    private static bool _registered;

    /// <summary>注册程序集解析回调（幂等；可重复调用）。</summary>
    [ModuleInitializer]
    internal static void Register()
    {
        if (_registered) return;
        _registered = true;
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;

        // 兼容开发/发布目录未整理（没有 lib\）的情况：此时程序集都在 exe 旁边，由默认 TPA 解析，
        // Resolve 永远不会被调用，不影响正常运行。
    }

    private static Assembly? Resolve(object? sender, ResolveEventArgs args)
    {
        try
        {
            var simpleName = new AssemblyName(args.Name).Name;
            if (string.IsNullOrEmpty(simpleName)) return null;

            var separator = AppContext.BaseDirectory.EndsWith("\\", StringComparison.Ordinal) ? string.Empty : "\\";
            var path = AppContext.BaseDirectory + separator + "lib\\" + simpleName + ".dll";
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        }
        catch
        {
            // 解析失败交还给运行时处理（例如卫星资源程序集不存在时正常回退）。
            return null;
        }
    }
}
