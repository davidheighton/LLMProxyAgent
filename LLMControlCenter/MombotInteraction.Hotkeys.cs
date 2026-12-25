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
    private MombotPromptSurface GetMombotPromptSurface()
    {
        string promptVar = Core.ScriptRef.GetCurrentGameVar("$PLAYER~CURRENT_PROMPT", string.Empty);
        if (string.Equals(promptVar, "Command", StringComparison.OrdinalIgnoreCase))
            return MombotPromptSurface.Command;
        if (string.Equals(promptVar, "Citadel", StringComparison.OrdinalIgnoreCase))
            return MombotPromptSurface.Citadel;
        if (string.Equals(promptVar, "Planet", StringComparison.OrdinalIgnoreCase))
            return MombotPromptSurface.Planet;
        if (string.Equals(promptVar, "Computer", StringComparison.OrdinalIgnoreCase))
            return MombotPromptSurface.Computer;

        string currentLine = Core.ScriptRef.GetCurrentLine().Trim();
        string currentAnsi = Core.ScriptRef.GetCurrentAnsiLine();
        if (currentLine.StartsWith("Command [TL=", StringComparison.OrdinalIgnoreCase))
            return MombotPromptSurface.Command;
        if (currentLine.StartsWith("Planet command (", StringComparison.OrdinalIgnoreCase))
            return MombotPromptSurface.Planet;
        if (currentLine.StartsWith("Computer command [TL=", StringComparison.OrdinalIgnoreCase))
            return MombotPromptSurface.Computer;
        if (currentLine.Contains("Citadel", StringComparison.OrdinalIgnoreCase) ||
            currentLine.Contains("<Enter Citadel>", StringComparison.OrdinalIgnoreCase) ||
            currentAnsi.Contains("Citadel", StringComparison.OrdinalIgnoreCase))
        {
            return MombotPromptSurface.Citadel;
        }

        return MombotPromptSurface.Unknown;
    }

    private MombotGridContext BuildMombotGridContext()
    {
        int currentSector = Core.ScriptRef.GetCurrentSector();
        IReadOnlyList<int> adjacentSectors = _sessionDb?.GetSector(currentSector)?.Warp
            .Where(warp => warp > 0)
            .Select(warp => (int)warp)
            .Distinct()
            .ToArray()
            ?? Array.Empty<int>();

        return new MombotGridContext(
            GetMombotPromptSurface(),
            currentSector,
            adjacentSectors,
            ParseGameVarInt(Core.ScriptRef.GetCurrentGameVar("$PLANET~PLANET", "0")),
            _gameInstance?.IsConnected == true,
            _state.Photon);
    }

    private static int ParseGameVarInt(string value)
        => int.TryParse(value, out int parsed) ? parsed : 0;

    private async Task ExecuteMombotHotkeySelectionAsync(string commandOrAction)
    {
        if (string.IsNullOrWhiteSpace(commandOrAction))
        {
            EndMombotHotkeyPrompt();
            return;
        }

        EndMombotHotkeyPrompt();

        if (commandOrAction.StartsWith(":", StringComparison.Ordinal))
        {
            await ExecuteMombotHotkeyActionAsync(commandOrAction);
            return;
        }

        await ExecuteMombotHotkeyCommandAsync(commandOrAction);
    }

    private async Task ExecuteMombotHotkeyActionAsync(string actionRef)
    {
        string normalized = actionRef.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case ":user_interface~script_access":
                BeginMombotScriptPrompt();
                return;

            case ":menus~preferencesmenu":
                BeginMombotPreferencesMenu();
                return;

            case ":internal_commands~twarpswitch":
                ResetMombotPromptState();
                _parser.Feed("\r\x1b[K");
                _buffer.Dirty = true;
                BeginMombotPrompt("twarp ");
                return;

            case ":internal_commands~mowswitch":
                ResetMombotPromptState();
                _parser.Feed("\r\x1b[K");
                _buffer.Dirty = true;
                BeginMombotPrompt("mow ", NormalizeMombotMowHotkeyCommand);
                return;

            case ":internal_commands~stopmodules":
                await ExecuteMombotHotkeyCommandAsync("stopmodules");
                EnsureEmbeddedMombotClientAudible();
                ApplyMombotExecutionRefresh();
                return;

            case ":internal_commands~autocap":
            case ":internal_commands~autocapture":
                await ExecuteMombotHotkeyCommandAsync("cap");
                return;

            case ":internal_commands~autokill":
                await ExecuteMombotHotkeyCommandAsync("kill furb silent");
                return;

            case ":internal_commands~autorefurb":
                await ExecuteMombotHotkeyCommandAsync("refurb");
                return;

            case ":internal_commands~hkill":
            case ":holo_kill":
                await ExecuteMombotHotkeyCommandAsync("hkill");
                return;

            case ":internal_commands~htorp":
            case ":holotorp":
                await ExecuteMombotHotkeyCommandAsync("htorp");
                return;

            case ":internal_commands~surround":
                await ExecuteMombotHotkeyCommandAsync("surround");
                return;

            case ":internal_commands~xenter":
            case ":internal_commands~exit":
                await ExecuteMombotHotkeyCommandAsync("xenter");
                return;

            case ":internal_commands~clear":
                await ExecuteMombotHotkeyCommandAsync("clear");
                return;

            case ":internal_commands~kit":
                await ExecuteMombotHotkeyCommandAsync("macro_kit");
                return;

            case ":internal_commands~dock_shopper":
                await ExecuteMombotHotkeyCommandAsync("dock_shopper");
                return;

            case ":internal_commands~fotonswitch":
                await ExecuteMombotHotkeyCommandAsync(ResolveMombotPhotonHotkeyCommand());
                return;
        }

        await ExecuteMombotHotkeyInternalActionAsync(actionRef);
    }

    private string ResolveMombotPhotonHotkeyCommand()
    {
        string mode = Core.ScriptRef.GetCurrentGameVar("$BOT~MODE", string.Empty);
        return string.Equals(mode, "Foton", StringComparison.OrdinalIgnoreCase)
            ? "foton off"
            : "foton on p";
    }

    private async Task ExecuteMombotHotkeyCommandAsync(string command)
    {
        ResetMombotPromptState();
        _parser.Feed("\r\x1b[K");
        _buffer.Dirty = true;
        await ExecuteMombotUiCommandAsync(command);
    }

    private async Task ExecuteMombotHotkeyInternalActionAsync(string actionRef)
    {
        ResetMombotPromptState();
        _parser.Feed("\r\x1b[K");
        _buffer.Dirty = true;
        PublishMombotLocalMessage($"Mombot could not execute hotkey action {actionRef}: no native mapping is defined for this action.");
        ApplyMombotExecutionRefresh();
        await Task.CompletedTask;
    }

    private async Task ExecuteMombotHotkeyScriptAsync(int slot)
    {
        IReadOnlyList<MombotHotkeyScriptEntry> scripts = _mombotHotkeyScripts.Count > 0
            ? _mombotHotkeyScripts
            : LoadMombotHotkeyScripts();

        MombotHotkeyScriptEntry? selected = scripts.FirstOrDefault(entry => entry.Slot == slot);
        if (selected == null)
        {
            ResetMombotPromptState();
            _parser.Feed("\r\x1b[K");
            _buffer.Dirty = true;
            PublishMombotLocalMessage($"No Mombot hotkey script is configured for slot {slot % 10}.");
            return;
        }

        string scriptPath = selected.LoadReference;
        string resolvedPath = ResolveMombotFilePath(scriptPath);

        ResetMombotPromptState();
        _parser.Feed("\r\x1b[K");
        _buffer.Dirty = true;

        if (!File.Exists(resolvedPath))
        {
            PublishMombotLocalMessage(
                $"{scriptPath} does not exist in the configured Mombot script path. Check {ReadCurrentMombotVar("hotkey_scripts.cfg", "$SCRIPT_FILE")}.");
            return;
        }

        if (!_mombot.TryLoadScript(scriptPath, out string? error))
        {
            PublishMombotLocalMessage($"Mombot could not load {scriptPath}: {error}");
            return;
        }

        PublishMombotLocalMessage($"Mombot loaded script {selected.DisplayName} ({scriptPath}).");
        ApplyMombotExecutionRefresh();
        await Task.CompletedTask;
    }

    private bool TryResolveMombotHotkeyCommand(byte keyByte, out string? commandOrAction)
    {
        commandOrAction = null;

        MombotHotkeyConfigData config = LoadMombotHotkeyConfigData();
        IReadOnlyList<string> hotkeys = config.Hotkeys;
        if (keyByte == 0 || keyByte > hotkeys.Count)
            return false;

        string slotValue = hotkeys[keyByte - 1].Trim();
        if (!int.TryParse(slotValue, out int slot) || slot <= 0)
            return false;

        if (slot > config.CustomCommands.Length)
            return false;

        string entry = config.CustomCommands[slot - 1].Trim();
        if (string.IsNullOrWhiteSpace(entry) || entry == "0")
            return false;

        commandOrAction = entry;
        return true;
    }

    private IReadOnlyList<MombotHotkeyScriptEntry> LoadMombotHotkeyScripts()
    {
        string filePath = ResolveMombotCurrentFilePath("$SCRIPT_FILE");
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return Array.Empty<MombotHotkeyScriptEntry>();

        var scripts = new List<MombotHotkeyScriptEntry>();
        try
        {
            int slot = 1;
            foreach (string rawLine in File.ReadLines(filePath))
            {
                if (slot > 10)
                    break;

                string line = rawLine.Trim();
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                int quoteIndex = line.IndexOf('"');
                if (quoteIndex <= 0)
                    continue;

                string loadReference = NormalizeMombotHotkeyScriptReference(line[..quoteIndex].Trim());
                string displayName = line[quoteIndex..].Trim().Trim('"').Trim();
                if (string.IsNullOrWhiteSpace(loadReference))
                    continue;

                scripts.Add(new MombotHotkeyScriptEntry(
                    slot,
                    loadReference,
                    string.IsNullOrWhiteSpace(displayName) ? Path.GetFileNameWithoutExtension(loadReference) : displayName));
                slot++;
            }
        }
        catch
        {
            return Array.Empty<MombotHotkeyScriptEntry>();
        }

        return scripts;
    }

    private string NormalizeMombotHotkeyScriptReference(string loadReference)
    {
        if (string.IsNullOrWhiteSpace(loadReference))
            return string.Empty;

        string normalized = loadReference.Trim().Replace('\\', '/');
        string directPath = ResolveMombotFilePath(normalized);
        if (File.Exists(directPath))
            return normalized;

        if (!normalized.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase))
        {
            string prefixed = "scripts/" + normalized.TrimStart('/');
            if (File.Exists(ResolveMombotFilePath(prefixed)))
                return prefixed;
        }

        return normalized;
    }

    private string ResolveMombotCurrentFilePath(string currentVarName)
    {
        string relativePath = ReadCurrentMombotVar(string.Empty, currentVarName);
        return string.IsNullOrWhiteSpace(relativePath)
            ? string.Empty
            : ResolveMombotFilePath(relativePath);
    }

    private string ResolveMombotFilePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        string normalized = path.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized))
            return Path.GetFullPath(normalized);

        string programDir = CurrentInterpreter?.ProgramDir ?? GetEffectiveProxyProgramDir(GetEffectiveProxyScriptDirectory());
        return Path.GetFullPath(Path.Combine(programDir, normalized));
    }

    private void PublishMombotScriptPromptList(IReadOnlyList<MombotHotkeyScriptEntry> scripts)
    {
        if (scripts.Count == 0)
            return;

        _parser.Feed("\r\x1b[K");
        foreach (MombotHotkeyScriptEntry script in scripts)
        {
            string slotLabel = script.Slot == 10 ? "0" : script.Slot.ToString();
            _parser.Feed($"\r\n\x1b[1;33m{slotLabel})\x1b[0m {script.DisplayName}");
        }

        _parser.Feed("\r\n");
        _buffer.Dirty = true;
        FocusActiveTerminal();
    }

    private string BuildMombotScanMacro(bool holo, MombotGridContext context)
    {
        string macro = context.Surface == MombotPromptSurface.Citadel ? "q q z n " : string.Empty;
        macro += holo ? "szhzn* " : "sdz* ";

        if (context.Surface == MombotPromptSurface.Citadel && context.PlanetNumber > 0)
            macro += $"l {context.PlanetNumber}*  c  ";

        return macro;
    }

    private string BuildMombotMoveMacro(int sector)
    {
        int starDock = _sessionDb?.DBHeader.StarDock ?? 0;
        string macro = $"m {sector}*";

        if (sector <= 10 || sector == starDock)
            return macro;

        int shipMaxAttack = ParseGameVarInt(Core.ScriptRef.GetCurrentGameVar("$SHIP~SHIP_MAX_ATTACK", "0"));
        int attackCount = shipMaxAttack > 0
            ? Math.Min(_state.Fighters, shipMaxAttack)
            : 0;
        if (attackCount > 0)
            macro += $"za{attackCount}* * ";

        int surroundFigs = ParseGameVarInt(Core.ScriptRef.GetCurrentGameVar("$PLAYER~SURROUNDFIGS", "0"));
        if (surroundFigs > 0)
            macro += $"f  z  {surroundFigs}* z  c  d  *  ";

        int surroundLimp = ParseGameVarInt(Core.ScriptRef.GetCurrentGameVar("$PLAYER~SURROUNDLIMP", "0"));
        if (surroundLimp > 0)
            macro += $"  H  2  Z  {surroundLimp}*  Z C  *  ";

        int surroundMine = ParseGameVarInt(Core.ScriptRef.GetCurrentGameVar("$PLAYER~SURROUNDMINE", "0"));
        if (surroundMine > 0)
            macro += $"  H  1  Z  {surroundMine}*  Z C  *  ";

        return macro;
    }

    private void RememberMombotHistory(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return;

        string trimmed = input.Trim();
        if (_mombotCommandHistory.Count > 0 &&
            string.Equals(_mombotCommandHistory[^1], trimmed, StringComparison.Ordinal))
        {
            return;
        }

        _mombotCommandHistory.Add(trimmed);
        if (_mombotCommandHistory.Count > MombotCommandHistoryLimit)
            _mombotCommandHistory.RemoveAt(0);
    }

    private void ApplyMombotExecutionRefresh()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ApplyMombotExecutionRefresh, DispatcherPriority.Normal);
            return;
        }

        RefreshMombotUi();
        UpdateTemporaryMacroControls();
        RefreshStatusBar();
        RebuildProxyMenu();
        _buffer.Dirty = true;
        FocusActiveTerminal();
    }

    private void ExecuteMombotLocalInput(string input)
    {
        RecordMombotCommandHistory(input);
        EnsureEmbeddedMombotClientAudible();

        try
        {
            _mombot.TryExecuteLocalInput(input, out _);
        }
        catch (Exception ex)
        {
            Core.GlobalModules.DebugLog($"[MTC.Mombot] Local command failed for '{input}': {ex}\n");
            Core.GlobalModules.FlushDebugLog();
            PublishMombotLocalMessage($"mombot: command failed: {ex.Message}");
        }

        ApplyMombotExecutionRefresh();
    }

    private void RecordMombotCommandHistory(string input)
    {
        string trimmed = (input ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        RememberMombotHistory(trimmed);
        string existing = ReadCurrentMombotVar(
            string.Empty,
            "$BOT~HISTORYSTRING",
            "$HISTORYSTRING");

        string updated = trimmed + "<<|HS|>>" + existing;
        PersistMombotVars(
            updated,
            "$BOT~HISTORYSTRING",
            "$HISTORYSTRING");
    }

    private void EnsureMombotCommandHistoryLoaded()
    {
        string history = ReadCurrentMombotVar(
            string.Empty,
            "$BOT~HISTORYSTRING",
            "$HISTORYSTRING");

        if (string.IsNullOrWhiteSpace(history))
            return;

        string[] entries = history.Split("<<|HS|>>", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
            return;

        _mombotCommandHistory.Clear();

        // Mombot stores history newest-first; native prompt recall keeps oldest-to-newest.
        for (int i = entries.Length - 1; i >= 0; i--)
            RememberMombotHistory(entries[i]);
    }

    private async Task SendMombotServerMacroAsync(string macro)
    {
        if (_gameInstance == null || !_gameInstance.IsConnected)
        {
            PublishMombotLocalMessage("This Mombot action requires an active game connection.");
            return;
        }

        if (string.IsNullOrWhiteSpace(macro))
            return;

        await _gameInstance.SendToServerAsync(System.Text.Encoding.ASCII.GetBytes(TranslateMombotBurstText(macro)));
        FocusActiveTerminal();
    }

    private static string TranslateMombotBurstText(string text)
        => text.Replace("*", "\r", StringComparison.Ordinal);

    private async Task ExecuteMombotUiCommandAsync(string input)
    {
        await Task.Yield();

        if (_gameInstance == null)
        {
            PublishMombotLocalMessage("Mombot controls are only available while the embedded proxy is running.");
            return;
        }

        if (!_mombot.Enabled && !string.Equals(input, "bot", StringComparison.OrdinalIgnoreCase))
        {
            PublishMombotLocalMessage("Enable Mombot first.");
            return;
        }

        if (string.Equals(input.Trim(), "refresh", StringComparison.OrdinalIgnoreCase))
            _mombotStartupDataGatherPending = false;

        ExecuteMombotLocalInput(input);
    }

    private Task ShowMombotCommandPromptAsync(string initialValue = "")
    {
        BeginMombotPrompt(initialValue);
        return Task.CompletedTask;
    }
}
