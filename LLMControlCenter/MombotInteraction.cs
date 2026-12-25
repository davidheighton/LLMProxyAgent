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
    private const int MombotCommandHistoryLimit = 100;

    private void SyncMombotPromptStateFromLine(string line, string? ansiLine = null)
    {
        string trimmedLine = Core.AnsiCodes.NormalizeTerminalText(line).TrimStart();
        if (trimmedLine.StartsWith("You will have to start over from scratch!", StringComparison.OrdinalIgnoreCase))
        {
            MarkNativeMombotShipDestroyed();
        }

        bool isGamePromptLine = TryGetMombotPromptNameFromLine(line, out string promptName);
        if (!isGamePromptLine)
        {
            CancelPendingMombotInteractivePromptRedraw();
            return;
        }

        if (isGamePromptLine)
        {
            _mombotObservedGamePromptVersion++;
            _mombotLastObservedGamePromptPlain = Core.AnsiCodes.NormalizeTerminalText(line).TrimEnd();
            _mombotLastObservedGamePromptAnsi = string.IsNullOrWhiteSpace(ansiLine)
                ? _mombotLastObservedGamePromptPlain
                : SanitizeObservedPromptForDisplay(ansiLine);
            SetMombotCurrentVars(promptName, "$PLAYER~CURRENT_PROMPT", "$PLAYER~startingLocation", "$bot~startingLocation");
            SetMombotCurrentVars("0", "$relogging", "$connectivity~relogging");

            // When a native Mombot interactive prompt is open, reclaim the bottom line
            // after the server returns to a stable command/citadel prompt. We debounce
            // the redraw so echoed game prompts do not repaint over report/scan output.
            if (HasMombotInteractiveState() &&
                (string.Equals(promptName, "Command", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(promptName, "Citadel", StringComparison.OrdinalIgnoreCase)))
            {
                ScheduleMombotInteractivePromptRedraw(_mombotObservedGamePromptVersion);
            }
        }
    }

    private static string SanitizeObservedPromptForDisplay(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        StringBuilder? sanitized = null;

        for (int index = 0; index < text.Length; index++)
        {
            char value = text[index];

            // Mombot's legacy prompt probe uses #145/#8. Keep those bytes available to the
            // script engine, but never replay them into the visible terminal prompt.
            if (value == '\x91')
            {
                sanitized ??= new StringBuilder(text.Length);
                if (index + 1 < text.Length && text[index + 1] == '\b')
                    index++;
                continue;
            }

            if (value == '\b')
            {
                sanitized ??= new StringBuilder(text.Length);
                continue;
            }

            sanitized?.Append(value);
        }

        return sanitized == null ? text : sanitized.ToString();
    }

    private void CancelPendingMombotInteractivePromptRedraw()
    {
        unchecked
        {
            _mombotMacroPromptRedrawTicket++;
        }
    }

    private void ScheduleMombotInteractivePromptRedraw(int promptVersion)
    {
        int ticket;
        unchecked
        {
            ticket = ++_mombotMacroPromptRedrawTicket;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(120).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ticket != _mombotMacroPromptRedrawTicket)
                    return;

                if (!HasMombotInteractiveState())
                    return;

                if (_mombotObservedGamePromptVersion != promptVersion)
                    return;

                if (HasPendingTerminalDisplayBacklog())
                {
                    ScheduleMombotInteractivePromptRedraw(promptVersion);
                    return;
                }

                RedrawMombotPrompt();
            }, DispatcherPriority.Background);
        });
    }

    private async Task RunNativeMombotKeepaliveTickAsync()
    {
        try
        {
            await Task.Yield();

            if (_gameInstance == null)
            {
                _mombotLastKeepaliveLine = string.Empty;
                return;
            }

            if (_gameInstance.IsConnected &&
                !_gameAgentInputRedactionRequired &&
                _onlineRefreshCommandPromptObserved &&
                _gameAgent.IsAtTradeWarsCommandPrompt())
            {
                await SendKeepaliveEscapeAsync();
            }

            if (!_mombot.Enabled)
            {
                _mombotLastKeepaliveLine = string.Empty;
                return;
            }

            if (ShouldStopNativeMombotAfterDisconnect() || !ShouldNativeMombotAutoRelog())
            {
                _mombotLastKeepaliveLine = string.Empty;
                return;
            }

            if (IsNativeMombotRelogInProgress())
            {
                _mombotLastKeepaliveLine = string.Empty;
                return;
            }

            if (!_gameInstance.IsConnected)
            {
                _mombotLastKeepaliveLine = string.Empty;
                await TriggerNativeMombotRelogAsync(relogMessage: string.Empty, disconnectFirst: false);
                return;
            }

            string currentLine = NormalizeMombotPromptComparisonValue(Core.ScriptRef.GetCurrentLine());
            if (string.IsNullOrWhiteSpace(currentLine))
                return;

            bool stuckPrompt = IsNativeMombotReconnectPrompt(currentLine);
            if (stuckPrompt)
            {
                await TriggerNativeMombotRelogAsync(
                    relogMessage: $"Stuck on baffling prompt: [{currentLine}], so I relogged.*",
                    disconnectFirst: true);
                _mombotLastKeepaliveLine = string.Empty;
                return;
            }

            _mombotLastKeepaliveLine = currentLine;
        }
        finally
        {
            _mombotKeepaliveTickRunning = false;
        }
    }

    private void ObserveEmbeddedKeepaliveWatchLine(string line)
    {
        if (_gameInstance == null ||
            !_gameInstance.IsConnected ||
            !IsSessionTerminationWarningLine(line))
        {
            return;
        }

        _ = SendKeepaliveEscapeAsync();
    }

    private void ObserveNativeMombotWatchLine(string line)
    {
        if (_gameInstance == null || string.IsNullOrWhiteSpace(line))
            return;

        if (_gameInstance.IsConnected && IsSessionTerminationWarningLine(line))
            _ = SendKeepaliveEscapeAsync();

        if (!_mombot.Enabled ||
            (!_mombotStartupDataGatherPending && !_mombotStartupPostInitPending))
        {
            return;
        }

        if (Interlocked.Exchange(ref _nativeMombotStartupWatchScheduled, 1) != 0)
            return;

        _ = Task.Run(RunNativeMombotStartupWatchAsync);
    }

    private async Task RunNativeMombotStartupWatchAsync()
    {
        try
        {
            await TryRunNativeMombotInitialSettingsAsync().ConfigureAwait(false);
            await FinalizeNativeMombotStartupAsync().ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _nativeMombotStartupWatchScheduled, 0);
        }
    }

    private static bool IsSessionTerminationWarningLine(string line)
    {
        return !string.IsNullOrWhiteSpace(line) &&
            (line.Contains("Your session will be terminated in ", StringComparison.OrdinalIgnoreCase) ||
             line.Contains("You now have Thirty seconds until termination.", StringComparison.OrdinalIgnoreCase) ||
             line.Contains("Only TEN seconds remain.  Session termination is imminent.", StringComparison.OrdinalIgnoreCase));
    }

    private async Task SendKeepaliveEscapeAsync()
    {
        if (_gameInstance == null || !_gameInstance.IsConnected)
            return;

        await _gameInstance.SendToServerAsync(new byte[] { 0x1B });
        RegisterNativeMombotEscapeEchoSuppression();
    }

    private void RegisterNativeMombotEscapeEchoSuppression()
    {
        Interlocked.Increment(ref _pendingNativeMombotEscapeEchoSuppressions);
        Interlocked.Exchange(
            ref _nativeMombotEscapeEchoSuppressUntilUtcTicks,
            DateTime.UtcNow.AddSeconds(2).Ticks);
    }

    private byte[] FilterTerminalDisplayArtifacts(byte[] chunk)
    {
        if (chunk.Length == 0)
            return chunk;

        lock (_terminalDisplayArtifactSync)
        {
            List<byte>? filtered = null;
            int index = 0;

            if (_pendingTerminalSyncMarkerLeadByte)
            {
                _pendingTerminalSyncMarkerLeadByte = false;

                if (chunk[0] == 0x08)
                {
                    filtered = new List<byte>(Math.Max(0, chunk.Length - 1));
                    index = 1;
                }
                else
                {
                    filtered = new List<byte>(chunk.Length);
                }
            }

            if (_pendingTerminalSyncMarkerUtf8LeadByte)
            {
                _pendingTerminalSyncMarkerUtf8LeadByte = false;

                if (index < chunk.Length && chunk[index] == 0x91)
                {
                    filtered ??= new List<byte>(chunk.Length);
                    index++;
                    if (index < chunk.Length && chunk[index] == 0x08)
                    {
                        index++;
                    }
                    else if (index >= chunk.Length)
                    {
                        _pendingTerminalSyncMarkerLeadByte = true;
                    }
                }
                else
                {
                    filtered ??= new List<byte>(chunk.Length + 1);
                    filtered.Add(0xC2);
                }
            }

            for (; index < chunk.Length; index++)
            {
                byte value = chunk[index];

                if (_suppressingPendingNativeMombotEscapeSequence)
                {
                    filtered = EnsureTerminalDisplayFilteredBuffer(filtered, chunk, index);

                    if (!_suppressingPendingNativeMombotEscapeCsiBody)
                    {
                        if (value == (byte)'[')
                        {
                            _suppressingPendingNativeMombotEscapeCsiBody = true;
                            continue;
                        }

                        _suppressingPendingNativeMombotEscapeSequence = false;
                        _suppressingPendingNativeMombotEscapeCsiBody = false;
                        continue;
                    }

                    if (value >= 0x40 && value <= 0x7E)
                    {
                        _suppressingPendingNativeMombotEscapeSequence = false;
                        _suppressingPendingNativeMombotEscapeCsiBody = false;
                    }

                    continue;
                }

                if (ShouldSuppressPendingNativeMombotEscapeEcho(value))
                {
                    filtered = EnsureTerminalDisplayFilteredBuffer(filtered, chunk, index);
                    _suppressingPendingNativeMombotEscapeSequence = true;
                    _suppressingPendingNativeMombotEscapeCsiBody = false;
                    continue;
                }

                if (value == 0xC2)
                {
                    if (index + 1 < chunk.Length)
                    {
                        if (chunk[index + 1] == 0x91)
                        {
                            filtered = EnsureTerminalDisplayFilteredBuffer(filtered, chunk, index);
                            index++;
                            if (index + 1 < chunk.Length && chunk[index + 1] == 0x08)
                                index++;
                            else if (index + 1 >= chunk.Length)
                                _pendingTerminalSyncMarkerLeadByte = true;
                            continue;
                        }
                    }
                    else
                    {
                        filtered = EnsureTerminalDisplayFilteredBuffer(filtered, chunk, index);
                        _pendingTerminalSyncMarkerUtf8LeadByte = true;
                        continue;
                    }
                }

                if (value == 0x91)
                {
                    filtered = EnsureTerminalDisplayFilteredBuffer(filtered, chunk, index);
                    if (index + 1 < chunk.Length)
                    {
                        if (chunk[index + 1] == 0x08)
                        {
                            index++;
                            continue;
                        }
                    }
                    else
                    {
                        _pendingTerminalSyncMarkerLeadByte = true;
                        continue;
                    }

                    continue;
                }

                if (value == 0x1B &&
                    index + 6 < chunk.Length &&
                    chunk[index + 1] == (byte)'[' &&
                    chunk[index + 2] == (byte)'K' &&
                    chunk[index + 3] == 0x1B &&
                    chunk[index + 4] == (byte)'[' &&
                    chunk[index + 5] == (byte)'1' &&
                    chunk[index + 6] == (byte)'A')
                {
                    filtered = EnsureTerminalDisplayFilteredBuffer(filtered, chunk, index, 8);
                    filtered.Add(0x0D);
                    filtered.Add(0x1B);
                    filtered.Add((byte)'[');
                    filtered.Add((byte)'K');
                    filtered.Add(0x1B);
                    filtered.Add((byte)'[');
                    filtered.Add((byte)'1');
                    filtered.Add((byte)'A');
                    filtered.Add(0x0D);
                    filtered.Add(0x1B);
                    filtered.Add((byte)'[');
                    filtered.Add((byte)'K');
                    index += 6;
                    continue;
                }

                filtered?.Add(value);
            }

            return filtered == null ? chunk : filtered.ToArray();
        }
    }

    private static List<byte> EnsureTerminalDisplayFilteredBuffer(
        List<byte>? filtered,
        byte[] chunk,
        int preserveLength,
        int extraCapacity = 0)
    {
        if (filtered != null)
            return filtered;

        var result = new List<byte>(chunk.Length + extraCapacity);
        for (int copyIndex = 0; copyIndex < preserveLength; copyIndex++)
            result.Add(chunk[copyIndex]);

        return result;
    }

    private bool ShouldSuppressPendingNativeMombotEscapeEcho(byte value)
    {
        if (value != 0x1B)
            return false;

        int pending = Interlocked.CompareExchange(ref _pendingNativeMombotEscapeEchoSuppressions, 0, 0);
        if (pending <= 0)
            return false;

        long suppressUntilTicks = Interlocked.Read(ref _nativeMombotEscapeEchoSuppressUntilUtcTicks);
        if (suppressUntilTicks <= 0 || DateTime.UtcNow.Ticks > suppressUntilTicks)
        {
            Interlocked.Exchange(ref _pendingNativeMombotEscapeEchoSuppressions, 0);
            Interlocked.Exchange(ref _nativeMombotEscapeEchoSuppressUntilUtcTicks, 0);
            return false;
        }

        if (Interlocked.Decrement(ref _pendingNativeMombotEscapeEchoSuppressions) <= 0)
            Interlocked.Exchange(ref _nativeMombotEscapeEchoSuppressUntilUtcTicks, 0);

        return true;
    }

    private bool ShouldNativeMombotAutoRelog()
    {
        if (!IsMombotTruthy(ReadCurrentMombotVar("0", "$BOT~DORELOG", "$doRelog")) ||
            HasNativeMombotShipDestroyedFlag())
        {
            return false;
        }

        return !ShouldPromptForMombotRelogSettings(BuildMombotRelogDefaults());
    }

    private bool IsNativeMombotRelogInProgress()
    {
        return IsMombotTruthy(ReadCurrentMombotVar("0", "$relogging", "$connectivity~relogging")) ||
               IsNativeMombotRelogScriptLoaded();
    }

    private void HandleNativeMombotPostLoginScriptStop()
    {
        string macro = ConsumeNativeMombotPostLoginMacro();
        if (string.IsNullOrWhiteSpace(macro))
            return;

        Dispatcher.UIThread.Post(async () =>
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (_gameInstance?.IsConnected == true && IsNativeMombotPostLoginReady())
                    break;

                await Task.Delay(100);
            }

            if (_gameInstance == null || !_gameInstance.IsConnected || !IsNativeMombotPostLoginReady())
            {
                lock (_nativeMombotPostLoginMacroLock)
                {
                    if (string.IsNullOrWhiteSpace(_pendingNativeMombotPostLoginMacro))
                        _pendingNativeMombotPostLoginMacro = macro;
                }

                Core.GlobalModules.DebugLog($"[MTC.NativeBotStart] deferred post-login macro='{macro}' because login is not ready\n");
                Core.GlobalModules.FlushDebugLog();
                return;
            }

            Core.GlobalModules.DebugLog($"[MTC.NativeBotStart] sending post-login macro='{macro}'\n");
            Core.GlobalModules.FlushDebugLog();
            await SendMombotServerMacroAsync(macro);
            PersistMombotVars(string.Empty, "$BOT~STARTMACRO", "$bot~startMacro", "$startMacro");
        });
    }

    private static bool IsNativeMombotPostLoginReady()
    {
        if (IsMombotTruthy(ReadCurrentMombotVar("0", "$relogging", "$connectivity~relogging")))
            return false;

        string prompt = ReadCurrentMombotVar(string.Empty, "$PLAYER~CURRENT_PROMPT", "$PLAYER~startingLocation", "$bot~startingLocation");
        return string.Equals(prompt, "Command", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(prompt, "Citadel", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(prompt, "Planet", StringComparison.OrdinalIgnoreCase);
    }

    private void MarkNativeMombotShipDestroyed()
    {
        if (!HasNativeMombotShipDestroyedFlag())
        {
            Core.GlobalModules.DebugLog("[MTC.NativeBot] observed ship destroyed text; preserving return-after-destroyed state\n");
            Core.GlobalModules.FlushDebugLog();
        }

        PersistMombotVars("1", "$BOT~ISSHIPDESTROYED", "$bot~isShipDestroyed");
        PersistMombotVars("1", "$BOT~DO_NOT_RESUSCITATE", "$bot~do_not_resuscitate", "$do_not_resuscitate");
        SetMombotSessionVar("$BOT~ISSHIPDESTROYED", "1");
        SetMombotSessionVar("$bot~isShipDestroyed", "1");
        SetMombotSessionVar("$BOT~DO_NOT_RESUSCITATE", "1");
        SetMombotSessionVar("$bot~do_not_resuscitate", "1");
        SetMombotSessionVar("$do_not_resuscitate", "1");
    }

    private async Task TriggerNativeMombotRelogAsync(string relogMessage, bool disconnectFirst)
    {
        await Task.Yield();

        if (!_mombot.Enabled || _gameInstance == null || ShouldStopNativeMombotAfterDisconnect())
            return;

        if (!ShouldNativeMombotAutoRelog() || IsNativeMombotRelogInProgress())
            return;

        SetMombotCurrentVars("1", "$relogging", "$connectivity~relogging");
        if (!string.IsNullOrWhiteSpace(relogMessage))
            SetMombotCurrentVars(relogMessage, "$relog_message");

        if (disconnectFirst && _gameInstance.IsConnected)
            await _gameInstance.DisconnectFromServerAsync();

        await ExecuteMombotUiCommandAsync("relog");
    }

    private bool IsNativeMombotRelogScriptLoaded()
    {
        return IsNativeMombotScriptLoaded("relog.cts");
    }

    private bool IsNativeMombotReconnectPrompt(string line)
    {
        string normalized = NormalizeMombotPromptComparisonValue(line);
        if (string.IsNullOrWhiteSpace(normalized))
            return false;

        string gameMenuPrompt = NormalizeMombotPromptComparisonValue(
            ReadCurrentMombotVar(string.Empty, "$GAME~GAME_MENU_PROMPT", "$GAME_MENU_PROMPT"));

        return (!string.IsNullOrWhiteSpace(gameMenuPrompt) &&
                string.Equals(normalized, gameMenuPrompt, StringComparison.OrdinalIgnoreCase)) ||
               string.Equals(normalized, "Enter your choice:", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, "Selection (? for menu):", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeMombotPromptComparisonValue(string value)
    {
        return Core.AnsiCodes.NormalizeTerminalText(value ?? string.Empty).Trim();
    }

    private string GetInitialMombotPromptName()
    {
        return GetMombotPromptSurface() switch
        {
            MombotPromptSurface.Command => "Command",
            MombotPromptSurface.Citadel => "Citadel",
            MombotPromptSurface.Planet => "Planet",
            _ => "Undefined",
        };
    }

    private static bool TryGetMombotPromptNameFromLine(string line, out string promptName)
    {
        promptName = string.Empty;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        if (line.StartsWith("Command [TL=", StringComparison.OrdinalIgnoreCase))
        {
            promptName = "Command";
            return true;
        }

        if (line.StartsWith("Computer command [TL=", StringComparison.OrdinalIgnoreCase))
        {
            promptName = "Computer";
            return true;
        }

        if (line.StartsWith("Citadel command (", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("<Enter Citadel>", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Citadel treasury contains", StringComparison.OrdinalIgnoreCase))
        {
            promptName = "Citadel";
            return true;
        }

        int commandIndex = line.IndexOf(" command (", StringComparison.OrdinalIgnoreCase);
        if (commandIndex > 0)
        {
            string candidate = line[..commandIndex].Trim();
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                promptName = candidate;
                return true;
            }
        }

        return false;
    }

    private static void SetMombotCurrentVars(string value, params string[] names)
    {
        foreach (string name in names)
            Core.ScriptRef.SetCurrentGameVar(name, value);
    }

    private static void MirrorMombotCurrentVars(string fallback, params string[] names)
    {
        SetMombotCurrentVars(ReadCurrentMombotVar(fallback, names), names);
    }

    private static string ReadCurrentMombotVar(string fallback, params string[] names)
    {
        foreach (string name in names)
        {
            string value = Core.ScriptRef.GetCurrentGameVar(name, string.Empty);
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return fallback;
    }

    private static string ReadCurrentMombotSectorVar(string fallback, params string[] names)
    {
        string? firstNonEmpty = null;
        foreach (string name in names)
        {
            string value = Core.ScriptRef.GetCurrentGameVar(name, string.Empty);
            if (string.IsNullOrWhiteSpace(value))
                continue;

            firstNonEmpty ??= value;
            if (IsDefinedMombotSectorValue(value))
                return value;
        }

        return IsDefinedMombotSectorValue(fallback) ? fallback : (firstNonEmpty ?? fallback);
    }

    private void SyncMombotSpecialSectorVarsFromDatabase(bool persist)
    {
        if (_sessionDb == null)
            return;

        var header = _sessionDb.DBHeader;
        SyncMombotSpecialSectorVar(
            FormatMombotSector(header.StarDock),
            persist,
            "$STARDOCK",
            "$MAP~STARDOCK",
            "$MAP~stardock",
            "$BOT~STARDOCK",
            "$stardock");
        SyncMombotSpecialSectorVar(
            FormatMombotSector(header.Rylos),
            persist,
            "$MAP~RYLOS",
            "$MAP~rylos",
            "$BOT~RYLOS",
            "$rylos");
        SyncMombotSpecialSectorVar(
            FormatMombotSector(header.AlphaCentauri),
            persist,
            "$MAP~ALPHA_CENTAURI",
            "$MAP~alpha_centauri",
            "$BOT~ALPHA_CENTAURI",
            "$alpha_centauri");
    }

    private static void SyncMombotSpecialSectorVar(string sector, bool persist, params string[] names)
    {
        if (!IsDefinedMombotSectorValue(sector))
            return;

        if (persist)
            PersistMombotVars(sector, names);
        else
            SetMombotCurrentVars(sector, names);
    }

    private static string GetMombotVersionDisplay()
    {
        string major = ReadCurrentMombotVar("5", "$BOT~MAJOR_VERSION", "$bot~major_version", "$major_version");
        string minor = ReadCurrentMombotVar("0beta", "$BOT~MINOR_VERSION", "$bot~minor_version", "$minor_version");
        return string.IsNullOrWhiteSpace(minor) ? major : $"{major}.{minor}";
    }

    private static string FormatMombotSector(ushort? sector)
    {
        if (!sector.HasValue)
            return "0";

        ushort value = sector.Value;
        return value == 0 || value == ushort.MaxValue ? "0" : value.ToString();
    }

    private static string FirstMeaningfulMombotValue(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            string normalized = NormalizeMombotValue(candidate, treatSelfAsEmpty: true);
            if (!string.IsNullOrEmpty(normalized))
                return normalized;
        }

        return string.Empty;
    }

    private static string NormalizeMombotValue(string? value, bool treatSelfAsEmpty = false)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return string.Empty;
        if (string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        if (treatSelfAsEmpty && string.Equals(trimmed, "self", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        return trimmed;
    }

    private static bool IsDefinedMombotSectorValue(string? value)
    {
        if (!int.TryParse(value, out int sector))
            return false;

        return sector > 0 && sector != ushort.MaxValue;
    }

    private static string NormalizeGameLetter(string? value)
    {
        string normalized = NormalizeMombotValue(value);
        return string.IsNullOrEmpty(normalized) ? string.Empty : normalized[..1].ToUpperInvariant();
    }

    private static bool LooksLikeEstablishedRelogProfile(
        string loginName,
        string password,
        string gameLetter,
        string? traderName,
        string? gameStats,
        string? currentSector)
    {
        bool hasCredentials =
            !string.IsNullOrWhiteSpace(NormalizeMombotValue(loginName, treatSelfAsEmpty: true)) &&
            !string.IsNullOrWhiteSpace(NormalizeMombotValue(password)) &&
            !string.IsNullOrWhiteSpace(NormalizeGameLetter(gameLetter));

        bool hasTrader = !string.IsNullOrWhiteSpace(NormalizeMombotValue(traderName));
        bool hasGameStats = IsMombotTruthy(gameStats ?? string.Empty);
        bool hasCurrentSector = ParseGameVarInt(currentSector ?? "0") > 0;

        return hasCredentials && (hasTrader || hasGameStats || hasCurrentSector);
    }

    private static bool NormalizeEmbeddedRelogFlagsIfEstablished(EmbeddedGameConfig config)
    {
        config.Variables = NormalizeEmbeddedVariables(config.Variables);

        string loginName = NormalizeMombotValue(config.LoginName, treatSelfAsEmpty: true);
        string password = NormalizeMombotValue(config.Password);
        string gameLetter = NormalizeGameLetter(config.GameLetter);
        string traderName = config.Variables.TryGetValue("$PLAYER~TRADER_NAME", out string? trader) ? trader : string.Empty;
        string gameStats = config.Variables.TryGetValue("$GAME~GAMESTATS", out string? stats) ? stats : "0";
        string currentSector = config.Variables.TryGetValue("$PLAYER~CURRENT_SECTOR", out string? sector) ? sector : "0";

        if (!LooksLikeEstablishedRelogProfile(loginName, password, gameLetter, traderName, gameStats, currentSector))
            return false;

        bool changed = false;
        changed |= SetNormalizedEmbeddedVar(config.Variables, "$BOT~NEWGAMEDAY1", "0");
        changed |= SetNormalizedEmbeddedVar(config.Variables, "$BOT~NEWGAMEOLDER", "1");

        if (changed)
        {
            Core.GlobalModules.DebugLog(
                $"[MTC.RelogDefaults] normalized stale relog flags in config for game='{config.Name}'\n");
        }

        return changed;
    }

    private static bool SetNormalizedEmbeddedVar(IDictionary<string, string> vars, string name, string value)
    {
        if (vars.TryGetValue(name, out string? existing) && string.Equals(existing, value, StringComparison.Ordinal))
            return false;

        vars[name] = value;
        return true;
    }

    private string GetEffectiveProxyScriptDirectory()
    {
        if (!string.IsNullOrWhiteSpace(CurrentInterpreter?.ScriptDirectory))
            return CurrentInterpreter.ScriptDirectory;

        if (!string.IsNullOrWhiteSpace(_appPrefs.ScriptsDirectory))
            return NormalizeScriptDirectoryValue(_appPrefs.ScriptsDirectory);

        if (!string.IsNullOrWhiteSpace(_embeddedGameConfig?.ScriptDirectory))
            return NormalizeScriptDirectoryValue(_embeddedGameConfig.ScriptDirectory);

        return Core.SharedPathSettingsStore.GetDefaultScriptsDirectory(_appPrefs.ProgramDirectory);
    }

    private static string GetEffectiveProxyProgramDir(string scriptDirectory)
    {
        if (!string.IsNullOrWhiteSpace(AppPaths.ProgramDir))
            return AppPaths.ProgramDir;

        string trimmed = scriptDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetDirectoryName(trimmed) ?? trimmed;
    }

    private async Task EnsureSharedPathsConfiguredAsync()
    {
        if (_appPrefs.HasConfiguredSharedPaths)
            return;

        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage == null)
            return;

        string defaultProgramDir = Core.SharedPaths.GetDefaultProgramDir();
        IStorageFolder? startFolder = null;
        try
        {
            startFolder = await storage.TryGetFolderFromPathAsync(defaultProgramDir);
        }
        catch
        {
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select TWX Program Directory",
            SuggestedStartLocation = startFolder,
            AllowMultiple = false,
        });

        if (folders.Count == 0)
            return;

        string programDir = folders[0].Path.LocalPath;
        _appPrefs.ProgramDirectory = programDir;
        _appPrefs.ScriptsDirectory = Core.SharedPathSettingsStore.GetDefaultScriptsDirectory(programDir);
        _appPrefs.Save();
        AppPaths.SetConfiguredProgramDir(_appPrefs.ProgramDirectory);
        ApplyDebugLoggingPreferences();
        RebuildScriptsMenu();
    }

    private async Task OnProxyLoadScriptAsync()
    {
        await Task.Yield();

        var interpreter = CurrentInterpreter;
        bool remoteProxyScripts = interpreter == null && CanUseRemoteProxyScripts();
        if (interpreter == null && !remoteProxyScripts)
            return;

        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage == null)
            return;

        IStorageFolder? start = null;
        string preferred = !string.IsNullOrWhiteSpace(_appPrefs.ScriptsDirectory)
            ? _appPrefs.ScriptsDirectory
            : GetEffectiveProxyScriptDirectory();

        try
        {
            start = await storage.TryGetFolderFromPathAsync(preferred);
        }
        catch { }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load TWX Script",
            SuggestedStartLocation = start,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("TWX Scripts") { Patterns = ["*.ts", "*.cts"] },
                new FilePickerFileType("All Files") { Patterns = ["*"] },
            ],
        });

        if (files.Count == 0)
            return;

        string fullPath = files[0].Path.LocalPath;
        string scriptPath = fullPath;
        string scriptRoot = interpreter?.ScriptDirectory ?? GetEffectiveProxyScriptDirectory();
        if (!string.IsNullOrWhiteSpace(scriptRoot))
        {
            string fullRoot = Path.GetFullPath(scriptRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(fullPath);
            if (candidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                scriptPath = Path.GetRelativePath(scriptRoot, fullPath).Replace('\\', '/');
        }

        try
        {
            if (interpreter != null)
                Core.ProxyGameOperations.LoadScript(interpreter, scriptPath);
            else
                SendProxyMenuCommand($"ss {scriptPath}");
            _parser.Feed($"\x1b[1;36m[Loaded script: {scriptPath}]\x1b[0m\r\n");
            _buffer.Dirty = true;
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Load Script Failed", ex.Message);
        }

        RebuildProxyMenu();
        FocusActiveTerminal();
    }

    private async Task LoadQuickScriptAsync(string relativePath)
    {
        // Let the menu close before running synchronous proxy work that can
        // update the terminal and rebuild menus.
        await Task.Yield();

        var interpreter = CurrentInterpreter;
        bool remoteProxyScripts = interpreter == null && CanUseRemoteProxyScripts();
        if (interpreter == null && !remoteProxyScripts)
            return;

        try
        {
            if (interpreter != null)
                Core.ProxyGameOperations.LoadScript(interpreter, relativePath);
            else
                SendProxyMenuCommand($"ss {relativePath}");
            _parser.Feed($"\x1b[1;36m[Loaded quick script: {relativePath}]\x1b[0m\r\n");
            _buffer.Dirty = true;
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Quick Load Failed", ex.Message);
        }

        RebuildProxyMenu();
        FocusActiveTerminal();
    }

    private async Task SwitchBotAsync(string botName)
    {
        // Let the menu close before running synchronous bot-switch logic on
        // the UI thread, otherwise the dropdown can remain visually stuck.
        await Task.Yield();

        try
        {
            CurrentInterpreter?.SwitchBot(string.Empty, botName, stopBotScripts: true);
            _parser.Feed($"\x1b[1;36m[Switched bot: {botName}]\x1b[0m\r\n");
            _buffer.Dirty = true;
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Switch Bot Failed", ex.Message);
        }

        RebuildProxyMenu();
        FocusActiveTerminal();
    }

    private enum MombotPromptSurface
    {
        Unknown,
        Command,
        Citadel,
        Planet,
        Computer,
    }

    private enum MombotPreferencesPage
    {
        General,
        GameStats,
        Hotkeys,
        ShipInfo,
        PlanetTypes,
        PlanetList,
        TraderList,
    }

    private enum MombotPreferencesBlankSubmitBehavior
    {
        Ignore,
        Submit,
    }

    private sealed record MombotGridContext(
        MombotPromptSurface Surface,
        int CurrentSector,
        IReadOnlyList<int> AdjacentSectors,
        int PlanetNumber,
        bool Connected,
        int PhotonCount);

    private sealed record MombotHotkeyScriptEntry(
        int Slot,
        string LoadReference,
        string DisplayName);

    private sealed record MombotShipCatalogEntry(
        string Name,
        string Shields,
        string DefOdds,
        string OffOdds,
        string Cost,
        string MaxHolds,
        string MaxFighters,
        string InitHolds,
        string Tpw,
        bool Defender);

    private sealed record MombotPlanetCatalogEntry(
        string Name,
        string FuelMin,
        string FuelMax,
        string OrgMin,
        string OrgMax,
        string EquipMin,
        string EquipMax,
        bool Keeper);

}
