using System.Text;
using System.Text.RegularExpressions;

namespace EasyModels.Services;

/// <summary>Splits a pasted command into arguments and joins arguments back into one line.</summary>
public static partial class CommandLine
{
    /// <summary>
    /// Splits like Windows does for most programs: spaces separate, double or single quotes group.
    /// Line continuations (` ^ \ at a line end) and a leading PowerShell "&amp;" or prompt are ignored.
    /// </summary>
    public static List<string> Split(string text)
    {
        text = Continuation().Replace(text, " ");
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        text = LeadingNoise().Replace(text, "");

        var args = new List<string>();
        var cur = new StringBuilder();
        bool inToken = false;
        char quote = '\0';
        foreach (var ch in text)
        {
            if (quote != '\0')
            {
                if (ch == quote) quote = '\0';
                else cur.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
                inToken = true;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (inToken) { args.Add(cur.ToString()); cur.Clear(); inToken = false; }
            }
            else
            {
                cur.Append(ch);
                inToken = true;
            }
        }
        if (inToken) args.Add(cur.ToString());
        return args;
    }

    /// <summary>Joins arguments for display or copying; quotes those with spaces or nothing in them.</summary>
    public static string Join(IEnumerable<string> args) =>
        string.Join(' ', args.Select(a => a.Length == 0 || a.Any(char.IsWhiteSpace) ? "\"" + a + "\"" : a));

    [GeneratedRegex(@"[`^\\][ \t]*\r?\n")]
    private static partial Regex Continuation();

    [GeneratedRegex(@"^(?:PS [^>]*>\s*|[$>]\s+|&\s+)")]
    private static partial Regex LeadingNoise();
}
