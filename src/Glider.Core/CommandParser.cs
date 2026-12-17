using System.Globalization;
using System.Text;

namespace Glider.Core;

public sealed record ParsedCommand(
    string Verb,
    double? X = null,
    double? Y = null,
    double? X2 = null,
    double? Y2 = null,
    int? Dx = null,
    int? Dy = null,
    string Button = "left",
    int ClickCount = 1,
    string? Text = null,
    string? KeyCombo = null,
    int? WaitMs = null,
    int? ElementId = null)
{
    public bool IsElementCommand => Verb is "el_press" or "el_type" or "el_focus" or "el_click";

    public bool IsPointerMutating => Verb is "move" or "click" or "double" or "drag" or "scroll" or "type" or "press" or "hold" or "release" || IsElementCommand;

    public bool IsInputPosting => Verb is "move" or "click" or "double" or "drag" or "scroll" or "type" or "press" or "hold" or "release" or "wait" || IsElementCommand;

    public bool IsDrawOrNonAct => Verb is "circle" or "arrow" or "highlight" or "box" or "ellipse" or "line" or "label" or "card" or "text" or "step" or "clear" or "erase" or "answer" or "say" or "done" or "point" or "note" or "task";
}

/// <summary>
/// Deterministic line parser matching Glider brain command syntax &amp; aliases.
/// </summary>
public static class CommandLineParser
{
    public static bool TryParse(string? rawLine, out ParsedCommand? command)
    {
        command = null;
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return false;
        }

        var line = rawLine.Trim();
        var tokens = Tokenize(line);
        if (tokens.Count == 0)
        {
            return false;
        }

        var rawVerb = tokens[0].ToLowerInvariant();
        var verb = rawVerb switch
        {
            "doubleclick" or "double_click" or "dblclick" => "double",
            "rightclick" or "right_click" => "click",
            "mouse_move" or "hover" => "move",
            "key" or "hotkey" or "keypress" => "press",
            "sleep" => "wait",
            "finish" => "done",
            "write" => "type",
            _ => rawVerb
        };

        // Element refs (#N)
        if (tokens.Count >= 2 && tokens[1].StartsWith('#') && int.TryParse(tokens[1][1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var elId))
        {
            switch (verb)
            {
                case "press" or "click":
                    command = new ParsedCommand("el_press", ElementId: elId);
                    return true;
                case "focus":
                    command = new ParsedCommand("el_focus", ElementId: elId);
                    return true;
                case "type" when tokens.Count >= 3:
                    command = new ParsedCommand("el_type", ElementId: elId, Text: tokens[2]);
                    return true;
                case "point":
                    command = new ParsedCommand("point", ElementId: elId, Text: tokens.Count >= 3 ? tokens[2] : null);
                    return true;
            }
        }

        switch (verb)
        {
            case "move" when TryNums(tokens, 1, 2, out var m):
                command = new ParsedCommand("move", X: m[0], Y: m[1]);
                return true;

            case "click" when TryNums(tokens, 1, 2, out var c):
            {
                var btn = rawVerb is "rightclick" or "right_click" ? "right" : "left";
                var count = 1;
                foreach (var t in tokens.Skip(3))
                {
                    var tl = t.ToLowerInvariant();
                    if (tl is "left" or "right" or "middle") btn = tl;
                    else if (tl.StartsWith('x') && int.TryParse(tl[1..], out var n) && n >= 1) count = n;
                }
                command = new ParsedCommand("click", X: c[0], Y: c[1], Button: btn, ClickCount: count);
                return true;
            }

            case "double" when TryNums(tokens, 1, 2, out var dbl):
                command = new ParsedCommand("double", X: dbl[0], Y: dbl[1], ClickCount: 2);
                return true;

            case "drag" when TryNums(tokens, 1, 4, out var dr):
                command = new ParsedCommand("drag", X: dr[0], Y: dr[1], X2: dr[2], Y2: dr[3]);
                return true;

            case "scroll" when TryNums(tokens, 1, 4, out var sc):
                command = new ParsedCommand("scroll", X: sc[0], Y: sc[1], Dx: (int)Math.Round(sc[2]), Dy: (int)Math.Round(sc[3]));
                return true;

            case "type" when tokens.Count >= 2:
                command = new ParsedCommand("type", Text: tokens[1]);
                return true;

            case "press" or "hold" or "release" when tokens.Count >= 2:
                command = new ParsedCommand(verb, KeyCombo: string.Join(" ", tokens.Skip(1)));
                return true;

            case "wait" when TryNums(tokens, 1, 1, out var w):
                command = new ParsedCommand("wait", WaitMs: Math.Clamp((int)Math.Round(w[0]), 0, 30_000));
                return true;

            case "point":
                if (TryNums(tokens, 1, 2, out var pt))
                {
                    command = new ParsedCommand("point", X: pt[0], Y: pt[1], Text: tokens.Count >= 3 ? tokens[2] : null);
                    return true;
                }
                command = new ParsedCommand("point", Text: tokens.Count >= 2 ? tokens[1] : null);
                return true;

            default:
                command = new ParsedCommand(verb, Text: tokens.Count > 1 ? string.Join(" ", tokens.Skip(1)) : null);
                return true;
        }
    }

    private static bool TryNums(List<string> tokens, int start, int count, out double[] values)
    {
        values = new double[count];
        if (tokens.Count < start + count)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            var s = tokens[start + i].TrimEnd(',');
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
            {
                return false;
            }
        }
        return true;
    }

    public static List<string> Tokenize(string input)
    {
        var list = new List<string>();
        var i = 0;
        while (i < input.Length)
        {
            while (i < input.Length && (char.IsWhiteSpace(input[i]) || input[i] == ',')) i++;
            if (i >= input.Length) break;

            if (input[i] is '"' or '\'')
            {
                var q = input[i++];
                var sb = new StringBuilder();
                while (i < input.Length && input[i] != q)
                {
                    if (input[i] == '\\' && i + 1 < input.Length)
                    {
                        i++;
                        sb.Append(input[i] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => input[i] });
                    }
                    else
                    {
                        sb.Append(input[i]);
                    }
                    i++;
                }
                if (i < input.Length && input[i] == q) i++;
                list.Add(sb.ToString());
            }
            else
            {
                var start = i;
                while (i < input.Length && !char.IsWhiteSpace(input[i]) && input[i] != ',') i++;
                list.Add(input[start..i]);
            }
        }
        return list;
    }
}
