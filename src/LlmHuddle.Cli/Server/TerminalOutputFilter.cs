using System.Text;

namespace LlmHuddle.Cli.Server;

/// <summary>Forward display operations from the child PTY, without allowing it to program the
/// owner terminal's clipboard, title, responses, or device controls. State spans HTTP chunks.</summary>
internal sealed class TerminalOutputFilter
{
    private enum State { Text, Escape, Csi, String, EndString, DiscardCsi }
    private State _state;
    private readonly StringBuilder _parameters = new();

    public void Reset() { _state = State.Text; _parameters.Clear(); }

    public string Feed(string chunk)
    {
        var output = new StringBuilder();
        foreach (var c in chunk)
        {
            switch (_state)
            {
                case State.String:
                    if (c is '\a' or '\u009c') Reset();
                    else if (c == '\u001b') _state = State.EndString;
                    break;
                case State.EndString:
                    if (c == '\\') Reset();
                    else _state = c == '\u001b' ? State.EndString : State.String;
                    break;
                case State.Escape:
                    _state = c switch { '[' => State.Csi, ']' or 'P' or 'X' or '^' or '_' => State.String, _ => State.Text };
                    break;
                case State.Csi:
                    if (c is >= '@' and <= '~')
                    {
                        var args = _parameters.ToString();
                        var display = args.StartsWith('?')
                            ? (c is 'h' or 'l') && (args is "?25" or "?1049")
                            : "ABCDEFGHJKLMPSTXdfmsu".Contains(c);
                        if (display) output.Append("\u001b[").Append(args).Append(c);
                        Reset();
                    }
                    else if (_parameters.Length < 128 && (char.IsAsciiDigit(c) || c is ';' or ':' || c == '?' && _parameters.Length == 0))
                        _parameters.Append(c);
                    else _state = State.DiscardCsi;
                    break;
                case State.DiscardCsi:
                    if (c is >= '@' and <= '~') Reset();
                    break;
                default:
                    if (c == '\u001b') _state = State.Escape;
                    else if (c == '\u009b') _state = State.Csi;
                    else if (c is '\u009d' or '\u0090' or '\u0098' or '\u009e' or '\u009f') _state = State.String;
                    else if (!char.IsControl(c) || c is '\r' or '\n' or '\b' or '\t') output.Append(c);
                    break;
            }
        }
        return output.ToString();
    }
}
