using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TidyPublish;

/// <summary>
/// 整理 GameAgent 的发布目录，让根目录保持清爽，同时不破坏 .NET 与 Windows App SDK 的加载规则：
/// 1) 托管程序集（.NET 运行时库、WinUI 投影、应用自身依赖等）移动到 lib\，并从 GameAgent.deps.json 的 runtime
///    资产列表中移除。应用在 Services\LibraryResolver.cs 中注册了 AssemblyResolve，会从 lib\ 按需加载这些程序集；
///    之所以不能用 deps.json 的相对路径直接指向子目录，是因为 .NET 8 宿主解析 TPA 时只取文件名在 exe 目录查找。
///    GameAgent.dll（apphost 固定查找）、System.Private.CoreLib.dll（CoreCLR 直接按 exe 目录加载）、
///    System.Runtime.dll（[ModuleInitializer] 等启动期元数据需要）必须留在 exe 旁边；
/// 2) 只保留指定语言的 WinUI 框架资源目录（默认 zh-CN、en-us），删除其余几十个语言目录（内容是 .mui 资源，缺失会回退）；
/// 3) 编译期元数据（*.winmd）移入 metadata\，调试符号（*.pdb）移入 symbols\，调试工具（createdump.exe）移入 tools\。
/// 原生 DLL（Windows App SDK 运行时、coreclr 等）保留在根目录：Windows 加载器只从 exe 所在目录解析它们的相互依赖。
/// 脚本可重复运行（幂等）。
/// </summary>
internal static class Program
{
    private const string MainAssembly = "GameAgent.dll";
    private const string DepsFileName = "GameAgent.deps.json";

    /// <summary>必须留在 exe 同目录、不能进 lib\ 的程序集：
    /// GameAgent.dll —— apphost 固定按 exe 同目录查找主程序集；
    /// System.Private.CoreLib.dll —— CoreCLR 启动时直接按 exe 目录加载（不经过 TPA）；
    /// System.Runtime.dll —— 模块初始化器特性与基础类型转发在 LibraryResolver 注册解析回调之前就要被解析。</summary>
    private static readonly HashSet<string> KeepInRoot = new(StringComparer.OrdinalIgnoreCase)
    {
        "GameAgent.dll",
        "System.Private.CoreLib.dll",
        "System.Runtime.dll"
    };
    private static readonly string[] DefaultLocales = { "zh-CN", "en-us" };
    private static readonly Regex LocaleDirRegex = new(@"^[a-z]{2,3}(-[A-Za-z]{2,8}){1,2}$", RegexOptions.Compiled);

    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("用法: TidyPublish <发布目录> [--keep-locales zh-CN,en-us] [--keep-all-locales]");
            return args.Length == 0 ? 1 : 0;
        }

        var dir = Path.GetFullPath(args[0]);
        var keepLocales = DefaultLocales;
        var cleanLocales = true;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--keep-locales" when i + 1 < args.Length:
                    keepLocales = args[++i]
                        .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    break;
                case "--keep-all-locales":
                    cleanLocales = false;
                    break;
                default:
                    Console.Error.WriteLine($"未知参数: {args[i]}");
                    return 1;
            }
        }

        try
        {
            Tidy(dir, keepLocales, cleanLocales);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("整理发布目录失败: " + ex.Message);
            return 1;
        }
    }

    private static void Tidy(string dir, string[] keepLocales, bool cleanLocales)
    {
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("发布目录不存在: " + dir);
        var depsPath = Path.Combine(dir, DepsFileName);
        if (!File.Exists(depsPath))
            throw new InvalidOperationException($"目录中没有 {DepsFileName}，不是 GameAgent 的发布目录: {dir}");
        foreach (var required in new[] { "GameAgent.exe", MainAssembly, "GameAgent.runtimeconfig.json", "GameAgent.pri" })
        {
            if (!File.Exists(Path.Combine(dir, required)))
                throw new InvalidOperationException("发布目录缺少必要文件: " + required);
        }

        // ---- 1) 托管程序集 → lib\ 并改写 deps.json ----
        var libDir = Path.Combine(dir, "lib");
        Directory.CreateDirectory(libDir);

        var jsonOptions = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        JsonObject root;
        using (var doc = JsonDocument.Parse(File.ReadAllText(depsPath), jsonOptions))
            root = JsonNode.Parse(doc.RootElement.GetRawText())!.AsObject();

        var managedFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root["targets"] is JsonObject targets)
        {
            foreach (var targetNode in targets)
            {
                if (targetNode.Value is not JsonObject target) continue;
                foreach (var libNode in target)
                {
                    if (libNode.Value is not JsonObject info) continue;
                    if (info["runtime"] is not JsonObject runtime) continue;

                    var entries = runtime.ToList();
                    runtime.Clear();
                    foreach (var entry in entries)
                    {
                        var baseName = entry.Key.Replace('\\', '/').Split('/').Last();
                        if (KeepInRoot.Contains(baseName))
                        {
                            runtime[entry.Key] = entry.Value?.DeepClone();
                            continue;
                        }
                        // 其余托管程序集不再出现在 deps.json 的 runtime 列表里（TPA 不含它们），
                        // 改由应用内的 LibraryResolver 在 AssemblyResolve 时从 lib\ 加载。
                        managedFiles.Add(baseName);
                    }
                }
            }
        }

        var movedManaged = 0;
        var alreadyManaged = 0;
        foreach (var name in managedFiles)
        {
            var src = Path.Combine(dir, name);
            var dst = Path.Combine(libDir, name);
            if (File.Exists(src))
            {
                File.Move(src, dst, overwrite: true);
                movedManaged++;
            }
            else if (File.Exists(dst))
            {
                alreadyManaged++;
            }
            else
            {
                Console.WriteLine("警告: deps.json 列出的程序集在发布目录中找不到: " + name);
            }
        }

        File.WriteAllText(depsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        // ---- 2) 语言资源目录 ----
        var keptLocales = new List<string>();
        var removedLocales = new List<string>();
        if (cleanLocales)
        {
            var keep = new HashSet<string>(keepLocales, StringComparer.OrdinalIgnoreCase);
            foreach (var sub in Directory.GetDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (!LocaleDirRegex.IsMatch(name) || !IsFrameworkLocaleDirectory(sub)) continue;
                if (keep.Contains(name))
                {
                    keptLocales.Add(name);
                    continue;
                }
                Directory.Delete(sub, recursive: true);
                removedLocales.Add(name);
            }
        }
        else
        {
            foreach (var sub in Directory.GetDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (LocaleDirRegex.IsMatch(name) && IsFrameworkLocaleDirectory(sub)) keptLocales.Add(name);
            }
        }
        keptLocales.Sort(StringComparer.OrdinalIgnoreCase);

        // ---- 3) 元数据 / 符号 / 工具 ----
        var movedWinmd = MoveByPattern(dir, "metadata", "*.winmd");
        var movedPdb = MoveByPattern(dir, "symbols", "*.pdb");
        var movedTools = MoveFiles(dir, "tools", new[] { "createdump.exe" });

        // ---- 汇总 ----
        Console.WriteLine($"发布目录已整理: {dir}");
        Console.WriteLine($"  托管程序集 → lib\\        : 移动 {movedManaged} 个（已在 lib\\ {alreadyManaged} 个；留在根目录 {KeepInRoot.Count} 个）");
        Console.WriteLine($"  框架语言资源目录           : 保留 {string.Join(", ", keptLocales)}；删除 {removedLocales.Count} 个");
        Console.WriteLine($"  WinRT 元数据 → metadata\\ : {movedWinmd} 个");
        Console.WriteLine($"  调试符号 → symbols\\      : {movedPdb} 个");
        Console.WriteLine($"  调试工具 → tools\\        : {movedTools} 个");
        Console.WriteLine($"  根目录剩余文件            : {Directory.GetFiles(dir).Length} 个；子目录 {Directory.GetDirectories(dir).Length} 个");
    }

    private static bool IsFrameworkLocaleDirectory(string path)
    {
        try
        {
            var files = Directory.GetFiles(path);
            if (files.Length == 0) return false;
            return files.All(f => f.EndsWith(".mui", StringComparison.OrdinalIgnoreCase));
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static int MoveByPattern(string dir, string subDir, string pattern)
    {
        var files = Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly);
        return MoveFiles(dir, subDir, files.Select(Path.GetFileName).Where(f => f != null).Select(f => f!).ToArray());
    }

    private static int MoveFiles(string dir, string subDir, IReadOnlyCollection<string> names)
    {
        if (names.Count == 0) return 0;
        var targetDir = Path.Combine(dir, subDir);
        Directory.CreateDirectory(targetDir);
        var moved = 0;
        foreach (var name in names)
        {
            var src = Path.Combine(dir, name);
            if (!File.Exists(src)) continue;
            File.Move(src, Path.Combine(targetDir, name), overwrite: true);
            moved++;
        }
        return moved;
    }
}
