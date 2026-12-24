// CommandLine —— 控制台命令行拆分（支持双引号包裹与反斜杠转义），不依赖任何外部库
using System.Text;

namespace XingYu.Commands;

/// <summary>命令行文本拆分工具：供控制台与命令分发复用。</summary>
public static class CommandLine
{
    /// <summary>把一行文本拆成参数数组；双引号内的空格保留，空行返回空数组。</summary>
    public static string[] Split(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return Array.Empty<string>();
        var result = new List<string>();
        var sb = new StringBuilder();
        var inQuote = false;
        var hasToken = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuote)
            {
                if (c == '\\' && i + 1 < line.Length)
                {
                    sb.Append(line[++i]);
                    hasToken = true;
                }
                else if (c == '"')
                {
                    inQuote = false;
                }
                else
                {
                    sb.Append(c);
                    hasToken = true;
                }
                continue;
            }

            if (c == '"')
            {
                inQuote = true;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    result.Add(sb.ToString());
                    sb.Clear();
                    hasToken = false;
                }
            }
            else
            {
                sb.Append(c);
                hasToken = true;
            }
        }
        if (hasToken) result.Add(sb.ToString());
        return result.ToArray();
    }
}
