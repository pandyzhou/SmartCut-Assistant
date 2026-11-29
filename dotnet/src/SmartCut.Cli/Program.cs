using System.Reflection;
using System.Text;

Console.OutputEncoding = Encoding.UTF8;

const string Usage = """
    用法：smartcut <命令>

    命令：
      version    显示版本
    """;

string version = typeof(Program).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage);
    return 0;
}

switch (args[0])
{
    case "version" or "--version":
        Console.WriteLine(version);
        return 0;
    default:
        Console.Error.WriteLine($"未知命令：{args[0]}");
        Console.Error.WriteLine(Usage);
        return 2;
}
