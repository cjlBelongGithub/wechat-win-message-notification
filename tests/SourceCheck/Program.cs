using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

var root = args.Length > 0 ? Path.GetFullPath(args[0]) : Directory.GetCurrentDirectory();
var source = Path.Combine(root, "WxToastNotifier");
if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
    .Where(f => !Path.GetRelativePath(source, f).Split(Path.DirectorySeparatorChar)
        .Any(p => p is "obj" or "bin" or "AppPackages")).ToList();
var errors = 0;
foreach (var file in files)
{
    var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file);
    foreach (var diagnostic in tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error))
    {
        Console.WriteLine(diagnostic);
        errors++;
    }
}
Console.WriteLine($"检查 {files.Count} 个 C# 文件，语法错误 {errors} 个。");
return errors == 0 ? 0 : 1;
