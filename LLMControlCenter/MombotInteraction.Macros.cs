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
    private void SendToTelnet(byte[] bytes)
    {
        if (_telnet.IsConnected)
            _telnet.SendRaw(bytes);
        else
            _parser.Feed("\x1b[33m[not connected]\x1b[0m\r\n");
    }

    private void RouteTerminalInput(byte[] bytes, Action<byte[]> forward)
    {
        if (_sensitiveTerminalInputInProgress)
        {
            ObserveForwardedServerInput(bytes);
            ObserveGameAgentSensitiveInput();
            forward(bytes);
            return;
        }

        RecordTemporaryMacroInput(bytes);
        RecordTerminalInputForRecording(bytes);

        if (TryHandleConfiguredMacroHotkey(bytes))
            return;

        if (TryHandleMombotPromptInput(bytes))
            return;

        if (bytes.Length > 1 && bytes[0] == 0x09)
        {
            if (TryInterceptMombotHotkeyAccess(new byte[] { 0x09 }))
            {
                byte[] remaining = bytes[1..];
                if (remaining.Length == 0)
                    return;

                if (TryHandleMombotPromptInput(remaining))
                    return;

                if (TryInterceptMombotCommandPrompt(remaining))
                    return;

                ObserveForwardedServerInput(remaining);
                ObserveGameAgentClientInput(remaining);
                forward(remaining);
                return;
            }
        }

        if (TryInterceptMombotHotkeyAccess(bytes))
            return;

        if (TryInterceptMombotCommandPrompt(bytes))
            return;

        ObserveForwardedServerInput(bytes);
        ObserveGameAgentClientInput(bytes);
        forward(bytes);
    }

    private void ObserveForwardedServerInput(byte[] bytes)
    {
        if (bytes.Length == 0)
            return;

        MarkGameTrafficActivity();
        int pendingCharacters = Volatile.Read(ref _serverInputPendingCharacters);
        foreach (byte value in bytes)
        {
            switch (value)
            {
                case 0x0D:
                case 0x0A:
                    pendingCharacters = 0;
                    break;

                case 0x08:
                case 0x7F:
                    pendingCharacters = Math.Max(0, pendingCharacters - 1);
                    break;

                default:
                    if (value >= 0x20)
                        pendingCharacters = Math.Min(4096, pendingCharacters + 1);
                    break;
            }
        }

        Volatile.Write(ref _serverInputPendingCharacters, pendingCharacters);
    }

    private bool HasPendingUserTypedServerCommand()
        => Volatile.Read(ref _serverInputPendingCharacters) > 0;

    private void ResetServerCommandTyping()
        => Volatile.Write(ref _serverInputPendingCharacters, 0);

    private void StartTemporaryMacroRecording()
    {
        if (!HasActiveMacroConnection())
        {
            ShowMacroNotice("temporary macro recording requires an active connection");
            return;
        }

        _temporaryMacroChunks.Clear();
        _temporaryMacroRecording = true;
        UpdateTemporaryMacroControls();
        ShowMacroNotice($"temporary macro recording started ({TemporaryMacroMaxCharacters} characters max)");
        FocusActiveTerminal();
    }

    private void StopTemporaryMacroRecording()
    {
        if (!_temporaryMacroRecording)
        {
            FocusActiveTerminal();
            return;
        }

        _temporaryMacroRecording = false;
        UpdateTemporaryMacroControls();
        string macroText = GetTemporaryMacroText();
        UpdateOpenQuickMacroPlayWindow(macroText, "Updated from latest recording.");
        ShowMacroNotice($"temporary macro recording stopped ({macroText.Length} characters)");
        FocusActiveTerminal();
    }

    private void ResetTemporaryMacroSession()
    {
        _temporaryMacroRecording = false;
        _temporaryMacroChunks.Clear();
        UpdateTemporaryMacroControls();
    }

    private void RecordTemporaryMacroInput(byte[] bytes)
    {
        if (!_temporaryMacroRecording || _suppressTemporaryMacroRecording || bytes.Length == 0)
            return;

        var currentBytes = new List<byte>(GetTemporaryMacroBytes());
        var acceptedBytes = new List<byte>(bytes.Length);
        bool reachedLimit = false;

        foreach (byte value in bytes)
        {
            currentBytes.Add(value);
            if (EncodeTemporaryMacroBytes(currentBytes).Length > TemporaryMacroMaxCharacters)
            {
                currentBytes.RemoveAt(currentBytes.Count - 1);
                reachedLimit = true;
                break;
            }

            acceptedBytes.Add(value);
        }

        if (acceptedBytes.Count > 0)
            _temporaryMacroChunks.Add(acceptedBytes.ToArray());

        if (!reachedLimit)
            return;

        _temporaryMacroRecording = false;
        UpdateTemporaryMacroControls();
        UpdateOpenQuickMacroPlayWindow(GetTemporaryMacroText(), "Updated from latest recording.");
        ShowMacroNotice($"temporary macro recorder stopped at {TemporaryMacroMaxCharacters} characters");
    }

    private Task PlayTemporaryMacroAsync()
    {
        if (_temporaryMacroRecording)
            return Task.CompletedTask;

        if (!HasActiveMacroConnection())
        {
            ShowMacroNotice("temporary macro playback requires an active connection");
            return Task.CompletedTask;
        }

        string macroText = GetTemporaryMacroText();
        if (string.IsNullOrWhiteSpace(macroText))
        {
            ShowMacroNotice("temporary macro is empty");
            return Task.CompletedTask;
        }

        if (_quickMacroPlayWindow is { IsVisible: true })
        {
            _quickMacroPlayWindow.Activate();
            return Task.CompletedTask;
        }

        var dialog = new MacroPlayDialog(
            macroText,
            ValidateTemporaryMacroText,
            allowHotkeyAssignment: true,
            existingBindings: _appPrefs.MacroBindings,
            playAsync: PlayQuickMacroFromDialogAsync);

        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_quickMacroPlayWindow, dialog))
                _quickMacroPlayWindow = null;

            if (!_mainWindowClosing)
                FocusActiveTerminal();
        };

        _quickMacroPlayWindow = dialog;
        ShowOwnedChildWindow(dialog, activate: false);
        return Task.CompletedTask;

        async Task<string?> PlayQuickMacroFromDialogAsync(MacroPlayDialog playDialog)
        {
            if (!TryDecodeTemporaryMacroText(playDialog.MacroText, out byte[] updatedMacroBytes, out string? parseError))
                return parseError ?? "temporary macro is invalid";

            _temporaryMacroChunks.Clear();
            if (updatedMacroBytes.Length > 0)
                _temporaryMacroChunks.Add(updatedMacroBytes);
            UpdateTemporaryMacroControls();

            if (playDialog.AssignToHotkey)
            {
                UpsertConfiguredMacroBinding(playDialog.AssignedHotkey, playDialog.MacroText);
                ShowMacroNotice($"saved quick macro to {playDialog.AssignedHotkey}");
            }

            return await PlayTemporaryMacroBurstAsync(_temporaryMacroChunks, playDialog.PlayCount);
        }
    }

    private void UpdateOpenQuickMacroPlayWindow(string macroText, string statusMessage)
    {
        if (_quickMacroPlayWindow is not { IsVisible: true } dialog)
            return;

        dialog.SetMacroText(macroText, statusMessage);
    }

    private Task<string?> PlayTemporaryMacroBurstAsync(IReadOnlyList<byte[]> macroChunks, int count)
    {
        if (macroChunks.Count == 0 || macroChunks.All(chunk => chunk.Length == 0))
            return Task.FromResult<string?>("Temporary macro is empty.");

        if (!HasActiveMacroConnection())
            return Task.FromResult<string?>("Temporary macros need an active game connection.");

        Action<byte[]>? send = _terminalInputHandler;
        if (send == null)
            return Task.FromResult<string?>("Temporary macros need an active game connection.");

        byte[] macroPayload = GetCombinedMacroPayload(macroChunks);
        if (macroPayload.Length == 0)
            return Task.FromResult<string?>("Temporary macro is empty.");

        if (!TryBuildRepeatedMacroPayload(macroPayload, count, out byte[] burstPayload, out string? burstError))
            return Task.FromResult<string?>(burstError ?? "Temporary macro burst is invalid.");

        _suppressTemporaryMacroRecording = true;
        try
        {
            send(burstPayload);
        }
        finally
        {
            _suppressTemporaryMacroRecording = false;
        }

        return Task.FromResult<string?>(null);
    }

    private string GetTemporaryMacroText()
        => EncodeTemporaryMacroBytes(GetTemporaryMacroBytes());

    private byte[] GetTemporaryMacroBytes()
    {
        return GetCombinedMacroPayload(_temporaryMacroChunks);
    }

    private static string EncodeTemporaryMacroBytes(IEnumerable<byte> bytes)
    {
        var builder = new System.Text.StringBuilder();
        foreach (byte value in bytes)
        {
            switch (value)
            {
                case (byte)'\r':
                    builder.Append('*');
                    break;
                case (byte)'*':
                    builder.Append(@"\*");
                    break;
                case (byte)'\\':
                    builder.Append(@"\\");
                    break;
                default:
                    if (value is >= 32 and <= 126)
                        builder.Append((char)value);
                    else
                        builder.Append(@"\x").Append(value.ToString("X2"));
                    break;
            }
        }

        return builder.ToString();
    }

    private string? ValidateTemporaryMacroText(string macroText)
    {
        if (string.IsNullOrWhiteSpace(macroText))
            return "Enter a macro before playback.";

        if (macroText.Length > TemporaryMacroMaxCharacters)
            return $"Temporary macros are limited to {TemporaryMacroMaxCharacters} characters.";

        return TryDecodeTemporaryMacroText(macroText, out _, out string? error)
            ? null
            : error ?? "Macro text is invalid.";
    }

    private static bool TryDecodeTemporaryMacroText(string macroText, out byte[] bytes, out string? error)
    {
        var values = new List<byte>(macroText.Length);

        for (int index = 0; index < macroText.Length; index++)
        {
            char current = macroText[index];
            if (current == '*')
            {
                values.Add((byte)'\r');
                continue;
            }

            if (current != '\\')
            {
                if (current > byte.MaxValue)
                {
                    bytes = [];
                    error = "Temporary macros support Latin-1 text only.";
                    return false;
                }

                values.Add((byte)current);
                continue;
            }

            if (index == macroText.Length - 1)
            {
                bytes = [];
                error = "A backslash must be followed by \\\\, \\*, or \\xNN.";
                return false;
            }

            char next = macroText[++index];
            switch (next)
            {
                case '\\':
                    values.Add((byte)'\\');
                    break;
                case '*':
                    values.Add((byte)'*');
                    break;
                case 'x':
                case 'X':
                    if (index + 2 >= macroText.Length ||
                        !byte.TryParse(macroText.Substring(index + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out byte hexValue))
                    {
                        bytes = [];
                        error = "Use \\x followed by two hex digits.";
                        return false;
                    }

                    values.Add(hexValue);
                    index += 2;
                    break;
                default:
                    bytes = [];
                    error = "A backslash must be followed by \\\\, \\*, or \\xNN.";
                    return false;
            }
        }

        bytes = values.ToArray();
        error = null;
        return true;
    }

    private void ShowMacroNotice(string message)
    {
        _parser.Feed($"\x1b[33m[{message}]\x1b[0m\r\n");
        _buffer.Dirty = true;
    }

    private bool TryHandleConfiguredMacroHotkey(byte[] bytes)
    {
        if (!TerminalControl.TryGetMacroHotkeyName(bytes, out string hotkey))
            return false;

        AppPreferences.MacroBinding? binding = _appPrefs.MacroBindings
            .LastOrDefault(entry =>
                string.Equals(entry.Hotkey, hotkey, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(entry.Macro));

        if (binding == null)
            return false;

        _ = PromptAndPlayConfiguredMacroAsync(binding);
        return true;
    }

    private static string ExpandConfiguredMacro(string macro)
        => string.IsNullOrEmpty(macro) ? string.Empty : macro.Replace("*", "\r");

    private static bool TryGetConfiguredCommandMacro(string macro, out string commandText)
    {
        string trimmed = macro?.Trim() ?? string.Empty;
        if (trimmed.StartsWith(">", StringComparison.Ordinal))
        {
            commandText = trimmed[1..].Trim();
            return true;
        }

        commandText = string.Empty;
        return false;
    }

    private static bool TryGetConfiguredScriptMacro(string macro, out string scriptReference)
    {
        string trimmed = macro?.Trim() ?? string.Empty;
        if (trimmed.StartsWith("$", StringComparison.Ordinal))
        {
            scriptReference = trimmed[1..].Trim();
            return true;
        }

        scriptReference = string.Empty;
        return false;
    }

    private void UpsertConfiguredMacroBinding(string hotkey, string macro)
    {
        string normalizedHotkey = NormalizeConfiguredMacroHotkey(hotkey);
        _appPrefs.MacroBindings.RemoveAll(binding =>
            string.Equals(binding.Hotkey, normalizedHotkey, StringComparison.OrdinalIgnoreCase));
        _appPrefs.MacroBindings.Add(new AppPreferences.MacroBinding
        {
            Hotkey = normalizedHotkey,
            Macro = macro,
        });
        _appPrefs.Save();
    }

    private static string NormalizeConfiguredMacroHotkey(string? hotkey)
    {
        string candidate = string.IsNullOrWhiteSpace(hotkey) ? "F1" : hotkey.Trim().ToUpperInvariant();
        return TerminalControl.SupportedMacroHotkeys.Contains(candidate, StringComparer.OrdinalIgnoreCase)
            ? candidate
            : "F1";
    }

    private async Task PromptAndPlayConfiguredMacroAsync(AppPreferences.MacroBinding binding)
    {
        string macro = binding.Macro;
        if (string.IsNullOrWhiteSpace(macro))
            return;

        if (!HasActiveMacroConnection())
        {
            _parser.Feed("\x1b[33m[macro requires an active connection]\x1b[0m\r\n");
            _buffer.Dirty = true;
            return;
        }

        var dialog = new MacroPlayDialog(macro);
        bool accepted = await dialog.ShowDialog<bool>(this);
        if (!accepted)
        {
            FocusActiveTerminal();
            return;
        }

        string updatedMacro = dialog.MacroText;
        if (!string.Equals(binding.Macro, updatedMacro, StringComparison.Ordinal))
        {
            binding.Macro = updatedMacro;
            _appPrefs.Save();
        }

        string? error = await PlayConfiguredMacroBurstAsync(updatedMacro, dialog.PlayCount);
        if (!string.IsNullOrWhiteSpace(error))
        {
            _parser.Feed($"\x1b[33m[{error}]\x1b[0m\r\n");
            _buffer.Dirty = true;
        }

        FocusActiveTerminal();
    }

    private async Task<string?> PlayConfiguredMacroBurstAsync(string macro, int count)
    {
        if (string.IsNullOrWhiteSpace(macro))
            return "Macro is empty.";

        if (TryGetConfiguredCommandMacro(macro, out string commandText))
            return await PlayConfiguredCommandMacroAsync(commandText, count);

        if (TryGetConfiguredScriptMacro(macro, out string scriptReference))
            return await PlayConfiguredScriptMacroAsync(scriptReference, count);

        if (!HasActiveMacroConnection())
            return "Macros need an active game connection.";

        Action<byte[]>? send = _terminalInputHandler;
        if (send == null)
            return "Macros need an active game connection.";

        string expanded = ExpandConfiguredMacro(macro);
        if (string.IsNullOrEmpty(expanded))
            return null;

        byte[] payload = System.Text.Encoding.Latin1.GetBytes(expanded);
        if (payload.Length == 0)
            return null;

        if (!TryBuildRepeatedMacroPayload(payload, count, out byte[] burstPayload, out string? burstError))
            return burstError ?? "Macro burst is invalid.";

        send(burstPayload);
        return null;
    }

    private async Task<string?> PlayConfiguredCommandMacroAsync(string commandText, int count)
    {
        if (string.IsNullOrWhiteSpace(commandText))
            return "Enter a native Mombot command after >.";

        if (_gameInstance == null)
            return "Command macros need the embedded proxy to be running.";

        for (int i = 0; i < count; i++)
            await ExecuteMombotUiCommandAsync(commandText);

        FocusActiveTerminal();
        return null;
    }

    private async Task<string?> PlayConfiguredScriptMacroAsync(string scriptReference, int count)
    {
        if (string.IsNullOrWhiteSpace(scriptReference))
            return "Enter a script name after $.";

        if (count > 1)
            return "Script macros can only be played once at a time.";

        var interpreter = CurrentInterpreter;
        if (interpreter == null)
            return "Script macros need the embedded proxy to be running.";

        string normalizedReference = scriptReference.Trim().Replace('\\', '/');

        try
        {
            await Task.Yield();
            Core.ProxyGameOperations.LoadScript(interpreter, normalizedReference);
            _parser.Feed($"\x1b[1;36m[Loaded macro script: {normalizedReference}]\x1b[0m\r\n");
            _buffer.Dirty = true;
            RebuildProxyMenu();
            RebuildScriptsMenu();
            FocusActiveTerminal();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static byte[] GetCombinedMacroPayload(IEnumerable<byte[]> chunks)
    {
        int totalLength = 0;
        foreach (byte[] chunk in chunks)
            totalLength += chunk.Length;

        if (totalLength == 0)
            return [];

        byte[] payload = new byte[totalLength];
        int offset = 0;
        foreach (byte[] chunk in chunks)
        {
            if (chunk.Length == 0)
                continue;

            Buffer.BlockCopy(chunk, 0, payload, offset, chunk.Length);
            offset += chunk.Length;
        }

        return payload;
    }

    private static bool TryBuildRepeatedMacroPayload(byte[] payload, int count, out byte[] burstPayload, out string? error)
    {
        burstPayload = [];
        error = null;

        if (payload.Length == 0 || count <= 0)
            return true;

        long totalLength = (long)payload.Length * count;
        if (totalLength > int.MaxValue)
        {
            error = "Macro burst is too large to send in one pass.";
            return false;
        }

        if (count == 1)
        {
            burstPayload = payload;
            return true;
        }

        burstPayload = new byte[(int)totalLength];
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            Buffer.BlockCopy(payload, 0, burstPayload, offset, payload.Length);
            offset += payload.Length;
        }

        return true;
    }

}
