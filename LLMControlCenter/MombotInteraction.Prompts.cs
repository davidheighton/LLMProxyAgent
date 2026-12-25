using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Core = TWXProxy.Core;

namespace MTC;

public partial class MainWindow
{
    private bool TryHandleMombotPromptInput(byte[] bytes)
    {
        if (!_mombot.Enabled)
        {
            if (HasMombotInteractiveState())
                CloseMombotInteractiveState();
            return false;
        }

        if (!_mombotPromptOpen && !_mombotHotkeyPromptOpen && !_mombotScriptPromptOpen && !_mombotPreferencesOpen)
            return false;

        if (_mombotPreferencesOpen)
            return TryHandleMombotPreferencesInput(bytes);

        if (_mombotScriptPromptOpen)
            return TryHandleMombotScriptPromptInput(bytes);

        if (_mombotHotkeyPromptOpen)
            return TryHandleMombotHotkeyPromptInput(bytes);

        if (_mombotMacroPromptOpen)
            return TryHandleMombotMacroPromptInput(bytes);

        if (!_mombotPromptOpen)
            return false;

        if (bytes.Length == 0)
            return true;

        if (MatchesMombotPromptSequence(bytes, 'A'))
        {
            RecallMombotPromptHistory(-1);
            return true;
        }

        if (MatchesMombotPromptSequence(bytes, 'B'))
        {
            RecallMombotPromptHistory(1);
            return true;
        }

        if (MatchesMombotPromptSequence(bytes, 'C'))
        {
            MoveMombotPromptCursor(1);
            return true;
        }

        if (MatchesMombotPromptSequence(bytes, 'D'))
        {
            MoveMombotPromptCursor(-1);
            return true;
        }

        if (MatchesMombotPromptSequence(bytes, 'H'))
        {
            SetMombotPromptCursor(0);
            return true;
        }

        if (MatchesMombotPromptSequence(bytes, 'F'))
        {
            SetMombotPromptCursor(_mombotPromptBuffer.Length);
            return true;
        }

        if (bytes.Length == 4 &&
            bytes[0] == 0x1B &&
            bytes[1] == (byte)'[' &&
            bytes[2] == (byte)'3' &&
            bytes[3] == (byte)'~')
        {
            if (DeleteMombotPromptCharacterAtCursor())
            {
                _mombotPromptHistoryIndex = _mombotCommandHistory.Count;
                _mombotPromptDraft = _mombotPromptBuffer;
                RedrawMombotPrompt();
            }
            return true;
        }

        if (bytes.Length == 1 && bytes[0] == 0x1B)
        {
            CancelMombotPrompt();
            return true;
        }

        bool changed = false;
        foreach (byte value in bytes)
        {
            switch (value)
            {
                case 0x08:
                case 0x7F:
                    changed = DeleteMombotPromptCharacterBeforeCursor() || changed;
                    break;

                case 0x0D:
                case 0x0A:
                    SubmitMombotPrompt();
                    return true;

                case 0x09:
                    BeginMombotHotkeyPrompt();
                    return true;

                default:
                    if (value >= 0x20)
                    {
                        if (value == (byte)'$')
                        {
                            CancelMombotPrompt();
                            return true;
                        }

                        if (value == (byte)'>' && _mombotPromptBuffer.Length == 0)
                        {
                            BeginMombotMacroPrompt();
                            return true;
                        }

                        InsertMombotPromptCharacter((char)value);
                        changed = true;
                    }
                    break;
            }
        }

        if (changed)
        {
            _mombotPromptHistoryIndex = _mombotCommandHistory.Count;
            _mombotPromptDraft = _mombotPromptBuffer;
            RedrawMombotPrompt();
        }

        return true;
    }

    private bool TryHandleMombotMacroPromptInput(byte[] bytes)
    {
        if (!_mombotMacroPromptOpen)
            return false;

        if (bytes.Length == 0)
            return true;

        foreach (byte value in bytes)
        {
            switch (value)
            {
                case 0x1B:
                case 0x0D:
                case 0x0A:
                    EndMombotMacroPrompt();
                    return true;

                case 0x09:
                    EndMombotMacroPrompt();
                    BeginMombotHotkeyPrompt();
                    return true;

                case (byte)'?':
                    PublishMombotLocalMessage(BuildMombotMacroHelpLine());
                    return true;

                default:
                    if (TryHandleMombotMacroKey(value))
                        return true;
                    break;
            }
        }

        PublishMombotLocalMessage(BuildMombotMacroHelpLine());
        return true;
    }

    private bool TryHandleMombotHotkeyPromptInput(byte[] bytes)
    {
        if (!_mombotHotkeyPromptOpen)
            return false;

        if (bytes.Length == 0)
            return true;

        foreach (byte value in bytes)
        {
            switch (value)
            {
                case 0x1B:
                case 0x0D:
                case 0x0A:
                    EndMombotHotkeyPrompt();
                    return true;

                case 0x09:
                    if (TryResolveMombotHotkeyCommand(0x09, out string? tabCommandOrAction) &&
                        !string.IsNullOrWhiteSpace(tabCommandOrAction))
                    {
                        _ = ExecuteMombotHotkeySelectionAsync(tabCommandOrAction);
                    }
                    else
                    {
                        _ = ExecuteMombotHotkeySelectionAsync(":INTERNAL_COMMANDS~stopModules");
                    }
                    return true;

                case (byte)'?':
                    _ = ExecuteMombotHotkeyCommandAsync("help");
                    return true;

                default:
                    if (value >= (byte)'0' && value <= (byte)'9')
                    {
                        _ = ExecuteMombotHotkeyScriptAsync(value == (byte)'0' ? 10 : value - (byte)'0');
                        return true;
                    }

                    if (TryResolveMombotHotkeyCommand(value, out string? commandOrAction) &&
                        !string.IsNullOrWhiteSpace(commandOrAction))
                    {
                        _ = ExecuteMombotHotkeySelectionAsync(commandOrAction);
                        return true;
                    }

                    EndMombotHotkeyPrompt();
                    return true;
            }
        }

        return true;
    }

    private bool TryHandleMombotScriptPromptInput(byte[] bytes)
    {
        if (!_mombotScriptPromptOpen)
            return false;

        if (bytes.Length == 0)
            return true;

        foreach (byte value in bytes)
        {
            switch (value)
            {
                case 0x1B:
                case 0x0D:
                case 0x0A:
                    EndMombotScriptPrompt();
                    return true;

                case (byte)'?':
                    PublishMombotScriptPromptList(_mombotHotkeyScripts);
                    RedrawMombotPrompt();
                    return true;

                default:
                    if (value >= (byte)'0' && value <= (byte)'9')
                    {
                        _ = ExecuteMombotHotkeyScriptAsync(value == (byte)'0' ? 10 : value - (byte)'0');
                        return true;
                    }

                    EndMombotScriptPrompt();
                    return true;
            }
        }

        return true;
    }

    private static bool MatchesMombotPromptSequence(byte[] bytes, char finalChar)
    {
        return bytes.Length == 3 &&
            bytes[0] == 0x1B &&
            bytes[1] == (byte)'[' &&
            bytes[2] == (byte)finalChar;
    }

    private void BeginMombotHotkeyPrompt()
    {
        if (_gameInstance == null)
        {
            PublishMombotLocalMessage("Mombot hotkeys are only available while the embedded proxy is running.");
            return;
        }

        if (!_mombot.Enabled)
        {
            PublishMombotLocalMessage("Enable Mombot first.");
            return;
        }

        bool preservePreferencesBotIsDeaf = _mombotPreferencesOpen;
        ResetMombotPromptState();
        if (preservePreferencesBotIsDeaf)
            PersistMombotBoolean(true, "$BOT~BOTISDEAF", "$BOT~botIsDeaf", "$bot~botIsDeaf", "$botIsDeaf");

        if (_mombotHotkeyPromptOpen)
            return;

        _mombotHotkeyPromptOpen = true;
        _mombotHotkeyScripts = Array.Empty<MombotHotkeyScriptEntry>();
        RedrawMombotPrompt();
    }

    private void EndMombotHotkeyPrompt()
    {
        _mombotHotkeyPromptOpen = false;
        _mombotScriptPromptOpen = false;
        _mombotHotkeyScripts = Array.Empty<MombotHotkeyScriptEntry>();

        if (_mombotPromptOpen)
            RedrawMombotPrompt();
        else
        {
            _parser.Feed("\r\x1b[K");
            _buffer.Dirty = true;
            FocusActiveTerminal();
        }
    }

    private void BeginMombotScriptPrompt()
    {
        IReadOnlyList<MombotHotkeyScriptEntry> scripts = LoadMombotHotkeyScripts();
        if (scripts.Count == 0)
        {
            PublishMombotLocalMessage("No Mombot hotkey scripts are configured.");
            return;
        }

        _mombotHotkeyPromptOpen = false;
        _mombotScriptPromptOpen = true;
        _mombotHotkeyScripts = scripts;

        PublishMombotScriptPromptList(scripts);
        RedrawMombotPrompt();
    }

    private void EndMombotScriptPrompt()
    {
        _mombotScriptPromptOpen = false;
        _mombotHotkeyScripts = Array.Empty<MombotHotkeyScriptEntry>();

        if (_mombotPromptOpen)
            RedrawMombotPrompt();
        else
        {
            _parser.Feed("\r\x1b[K");
            _buffer.Dirty = true;
            FocusActiveTerminal();
        }
    }

    private void BeginMombotPrompt(string initialValue = "", Func<string, string>? submitTransform = null)
    {
        if (_gameInstance == null)
        {
            PublishMombotLocalMessage("Mombot commands are only available while the embedded proxy is running.");
            return;
        }

        if (!_mombot.Enabled)
        {
            PublishMombotLocalMessage("Enable Mombot first.");
            return;
        }

        if (_mombotPromptOpen)
            return;

        EnsureMombotCommandHistoryLoaded();
        _mombotPromptOpen = true;
        _mombotPromptBuffer = initialValue;
        _mombotPromptDraft = initialValue;
        _mombotPromptSubmitTransform = submitTransform;
        _mombotPromptHistoryIndex = _mombotCommandHistory.Count;
        _mombotPromptCursorIndex = initialValue.Length;
        _mombotHotkeyPromptOpen = false;
        _mombotScriptPromptOpen = false;
        _mombotPreferencesOpen = false;
        _mombotMacroPromptOpen = false;
        _mombotMacroContext = null;
        _mombotHotkeyScripts = Array.Empty<MombotHotkeyScriptEntry>();
        RedrawMombotPrompt();
    }

    private void BeginMombotMacroPrompt()
    {
        if (!_mombotPromptOpen || _mombotMacroPromptOpen)
            return;

        if (_gameInstance == null || !_gameInstance.IsConnected)
        {
            PublishMombotLocalMessage("Mombot macros need an active game connection.");
            return;
        }

        MombotGridContext context = BuildMombotGridContext();
        if (context.Surface != MombotPromptSurface.Command &&
            context.Surface != MombotPromptSurface.Citadel)
        {
            PublishMombotLocalMessage("Mombot macros are available from command or citadel prompts.");
            return;
        }

        _mombotMacroContext = context;
        _mombotMacroPromptOpen = true;
        RedrawMombotPrompt();
    }

    private void EndMombotMacroPrompt()
    {
        _mombotMacroPromptOpen = false;
        _mombotMacroContext = null;
        RedrawMombotPrompt();
    }

    private string NormalizeMombotMowHotkeyCommand(string command)
    {
        string trimmed = (command ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return trimmed;

        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !string.Equals(parts[0], "mow", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        string configuredDropCount = ReadCurrentMombotVar("1", "$PLAYER~surroundFigs", "$PLAYER~SURROUNDFIGS").Trim();
        if (string.IsNullOrWhiteSpace(configuredDropCount))
            configuredDropCount = "1";

        return $"mow {parts[1]} {configuredDropCount}";
    }

    private void RecallMombotPromptHistory(int delta)
    {
        if (!_mombotPromptOpen || _mombotCommandHistory.Count == 0)
            return;

        int count = _mombotCommandHistory.Count;
        if (_mombotPromptHistoryIndex == count)
            _mombotPromptDraft = _mombotPromptBuffer;

        _mombotPromptHistoryIndex = Math.Clamp(_mombotPromptHistoryIndex + delta, 0, count);
        _mombotPromptBuffer = _mombotPromptHistoryIndex >= count
            ? _mombotPromptDraft
            : _mombotCommandHistory[_mombotPromptHistoryIndex];
        _mombotPromptCursorIndex = _mombotPromptBuffer.Length;
        RedrawMombotPrompt();
    }

    private void MoveMombotPromptCursor(int delta)
    {
        if (!_mombotPromptOpen)
            return;

        SetMombotPromptCursor(_mombotPromptCursorIndex + delta);
    }

    private void SetMombotPromptCursor(int index)
    {
        if (!_mombotPromptOpen)
            return;

        int normalized = Math.Clamp(index, 0, _mombotPromptBuffer.Length);
        if (normalized == _mombotPromptCursorIndex)
            return;

        _mombotPromptCursorIndex = normalized;
        RedrawMombotPrompt();
    }

    private void InsertMombotPromptCharacter(char value)
    {
        int cursor = Math.Clamp(_mombotPromptCursorIndex, 0, _mombotPromptBuffer.Length);
        _mombotPromptBuffer = _mombotPromptBuffer.Insert(cursor, value.ToString());
        _mombotPromptCursorIndex = cursor + 1;
    }

    private bool DeleteMombotPromptCharacterBeforeCursor()
    {
        int cursor = Math.Clamp(_mombotPromptCursorIndex, 0, _mombotPromptBuffer.Length);
        if (cursor <= 0)
            return false;

        _mombotPromptBuffer = _mombotPromptBuffer.Remove(cursor - 1, 1);
        _mombotPromptCursorIndex = cursor - 1;
        return true;
    }

    private bool DeleteMombotPromptCharacterAtCursor()
    {
        int cursor = Math.Clamp(_mombotPromptCursorIndex, 0, _mombotPromptBuffer.Length);
        if (cursor >= _mombotPromptBuffer.Length)
            return false;

        _mombotPromptBuffer = _mombotPromptBuffer.Remove(cursor, 1);
        return true;
    }

    private void CancelMombotPrompt()
    {
        if (!HasMombotInteractiveState())
            return;

        CloseMombotInteractiveState();
    }

    private void SubmitMombotPrompt()
    {
        if (!_mombotPromptOpen)
            return;

        string command = _mombotPromptBuffer;
        Func<string, string>? submitTransform = _mombotPromptSubmitTransform;
        string prompt = GetMombotPromptPrefix();

        ResetMombotPromptState();

        if (submitTransform != null)
            command = submitTransform(command);

        if (string.IsNullOrWhiteSpace(command))
        {
            _parser.Feed("\r\x1b[K");
            _buffer.Dirty = true;
            FocusActiveTerminal();
            return;
        }

        _parser.Feed("\r\x1b[K");
        _parser.Feed(prompt);
        _parser.Feed(command);
        _parser.Feed("\r\n");

        RecordMombotInteractiveCommandInGameLog(command);
        ExecuteMombotLocalInput(command);
    }

    private void RecordMombotInteractiveCommandInGameLog(string command)
    {
        var gameInstance = _gameInstance;
        if (gameInstance == null || string.IsNullOrWhiteSpace(command))
            return;

        gameInstance.Logger.RecordServerText(">" + command + "\r");
    }

    private void ResetMombotPromptState()
    {
        if (_mombotPreferencesOpen || _mombotPreferencesMenuDeafActive)
            ExitMombotPreferencesMenuDeaf();

        _mombotPromptOpen = false;
        _mombotHotkeyPromptOpen = false;
        _mombotScriptPromptOpen = false;
        _mombotPreferencesOpen = false;
        _mombotPreferencesCaptureSingleKey = false;
        _mombotPreferencesBlankSubmitBehavior = MombotPreferencesBlankSubmitBehavior.Ignore;
        _mombotPreferencesInputPrompt = string.Empty;
        _mombotPreferencesInputBuffer = string.Empty;
        _mombotPreferencesInputHandler = null;
        _mombotPreferencesHotkeySlot = 0;
        _mombotMacroPromptOpen = false;
        _mombotMacroContext = null;
        _mombotHotkeyScripts = Array.Empty<MombotHotkeyScriptEntry>();
        _mombotPromptBuffer = string.Empty;
        _mombotPromptDraft = string.Empty;
        _mombotPromptSubmitTransform = null;
        _mombotPromptHistoryIndex = _mombotCommandHistory.Count;
        _mombotPromptCursorIndex = 0;
    }

    private void RedrawMombotPrompt()
    {
        if (!_mombotPromptOpen && !_mombotHotkeyPromptOpen && !_mombotScriptPromptOpen && !_mombotPreferencesOpen)
            return;

        if (HasPendingTerminalDisplayBacklog())
        {
            ScheduleMombotInteractivePromptRedraw(_mombotObservedGamePromptVersion);
            return;
        }

        _parser.Feed("\r\x1b[K");
        _parser.Feed(
            _mombotPreferencesOpen ? GetMombotPreferencesPromptPrefix() :
            _mombotScriptPromptOpen ? GetMombotScriptPromptPrefix() :
            _mombotHotkeyPromptOpen ? GetMombotHotkeyPromptPrefix() :
            _mombotMacroPromptOpen ? GetMombotMacroPromptPrefix() :
            GetMombotPromptPrefix());
        if (_mombotPreferencesOpen)
        {
            if (_mombotPreferencesInputBuffer.Length > 0)
                _parser.Feed(_mombotPreferencesInputBuffer);
        }
        else if (!_mombotScriptPromptOpen && !_mombotHotkeyPromptOpen && !_mombotMacroPromptOpen && _mombotPromptBuffer.Length > 0)
        {
            _parser.Feed(_mombotPromptBuffer);
            int charsToMoveLeft = _mombotPromptBuffer.Length - Math.Clamp(_mombotPromptCursorIndex, 0, _mombotPromptBuffer.Length);
            if (charsToMoveLeft > 0)
                _parser.Feed($"\x1b[{charsToMoveLeft}D");
        }
        _buffer.Dirty = true;
        FocusActiveTerminal();
    }

    private string GetMombotPromptPrefix()
    {
        MTC.mombot.mombotStatusSnapshot snapshot = _mombot.GetStatusSnapshot();
        string mode = string.IsNullOrWhiteSpace(snapshot.Mode) ? "General" : snapshot.Mode;
        string botName = string.IsNullOrWhiteSpace(snapshot.BotName) ? "mombot" : snapshot.BotName;
        return $"\x1b[1;34m{{{mode}}}\x1b[0;37m {botName}\x1b[1;32m>\x1b[0m ";
    }

    private string GetMombotMacroPromptPrefix()
    {
        string options = "H=Holo D=Dens S=Surround X=Xenter";
        if (_mombotMacroContext is { AdjacentSectors.Count: > 0 } context)
        {
            string sectorKeys = string.Join(" ", context.AdjacentSectors
                .Take(10)
                .Select((sector, index) => $"{((index + 1) % 10)}={sector}"));
            options += " " + sectorKeys;
        }

        return $"\x1b[1;33m{{{options}}}\x1b[0;37m mombot\x1b[1;32m>\x1b[0m ";
    }

    private static string GetMombotHotkeyPromptPrefix()
    {
        return "\x1b[1;37m**Hotkey\x1b[1;32m>\x1b[0m ";
    }

    private static string GetMombotScriptPromptPrefix()
    {
        return "\x1b[1;37m***Scripts\x1b[1;32m>\x1b[0m ";
    }

    private string GetMombotPreferencesPromptPrefix()
    {
        string label = string.IsNullOrWhiteSpace(_mombotPreferencesInputPrompt)
            ? GetMombotPreferencesPageTitle(_mombotPreferencesPage)
            : _mombotPreferencesInputPrompt;
        return $"\x1b[1;37m{label}\x1b[1;32m>\x1b[0m ";
    }

}
