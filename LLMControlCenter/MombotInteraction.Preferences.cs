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
    private void BeginMombotPreferencesMenu(MombotPreferencesPage page = MombotPreferencesPage.General)
    {
        if (_gameInstance == null)
        {
            PublishMombotLocalMessage("Mombot preferences are only available while the embedded proxy is running.");
            return;
        }

        if (!_mombot.Enabled)
        {
            PublishMombotLocalMessage("Enable Mombot first.");
            return;
        }

        ResetMombotPromptState();
        _mombotPreferencesOpen = true;
        _mombotPreferencesPage = page;
        _mombotPreferencesShipPageStart = 1;
        _mombotPreferencesPlanetTypePageStart = 1;
        _mombotPreferencesPlanetListCursor = 2;
        _mombotPreferencesPlanetListNextCursor = 2;
        _mombotPreferencesPlanetListHasMore = false;
        _mombotPreferencesTraderListCursor = 2;
        _mombotPreferencesTraderListNextCursor = 2;
        _mombotPreferencesTraderListHasMore = false;

        EnterMombotPreferencesMenuDeaf();
        string subspace = ReadCurrentMombotVar("0", "$BOT~SUBSPACE", "$bot~subspace", "$subspace");
        string botPassword = ReadCurrentMombotVar(string.Empty, "$BOT~BOT_PASSWORD", "$bot~bot_password", "$bot_password");
        if (string.IsNullOrWhiteSpace(botPassword) && !string.Equals(subspace, "0", StringComparison.OrdinalIgnoreCase))
            PersistMombotVars(subspace, "$BOT~BOT_PASSWORD", "$bot~bot_password", "$bot_password");

        RenderMombotPreferencesPage();
    }

    private void EndMombotPreferencesMenu()
    {
        if (!_mombotPreferencesOpen)
            return;

        ExitMombotPreferencesMenuDeaf();
        _mombotPreferencesOpen = false;
        ClearMombotPreferencesInputState();
        _parser.Feed("\r\x1b[K");
        _buffer.Dirty = true;
        FocusActiveTerminal();
        ApplyMombotExecutionRefresh();
    }

    private void EnterMombotPreferencesMenuDeaf()
    {
        if (_gameInstance == null)
            return;

        if (!_mombotPreferencesMenuDeafActive)
        {
            _mombotPreferencesMenuDeafRestore = AnyMombotClientDeaf();
            _mombotPreferencesMenuDeafActive = true;
        }

        SetMombotClientsDeaf(true);
        PersistMombotBoolean(true, "$BOT~BOTISDEAF", "$BOT~botIsDeaf", "$bot~botIsDeaf", "$botIsDeaf");
    }

    private void ExitMombotPreferencesMenuDeaf()
    {
        if (!_mombotPreferencesMenuDeafActive)
            return;

        if (_mombotPreferencesMenuDeafRestore)
        {
            SetMombotClientsDeaf(true);
            PersistMombotBoolean(true, "$BOT~BOTISDEAF", "$BOT~botIsDeaf", "$bot~botIsDeaf", "$botIsDeaf");
        }
        else
        {
            SetMombotClientsDeaf(false);
            PersistMombotBoolean(false, "$BOT~BOTISDEAF", "$BOT~botIsDeaf", "$bot~botIsDeaf", "$botIsDeaf");
        }

        _mombotPreferencesMenuDeafActive = false;
        _mombotPreferencesMenuDeafRestore = false;
    }

    private bool AnyMombotClientDeaf()
    {
        if (_gameInstance == null)
            return false;

        int clientCount = _gameInstance.ClientCount;
        for (int i = 0; i < clientCount; i++)
        {
            if (_gameInstance.GetClientType(i) == Core.ClientType.Deaf)
                return true;
        }

        return false;
    }

    private void SetMombotClientsDeaf(bool deaf)
    {
        if (_gameInstance == null)
            return;

        int clientCount = _gameInstance.ClientCount;
        for (int i = 0; i < clientCount; i++)
        {
            Core.ClientType clientType = _gameInstance.GetClientType(i);
            if (deaf)
            {
                if (clientType == Core.ClientType.Standard)
                    _gameInstance.SetClientType(i, Core.ClientType.Deaf);
            }
            else if (clientType == Core.ClientType.Deaf)
            {
                _gameInstance.SetClientType(i, Core.ClientType.Standard);
            }
        }
    }

    private void ClearMombotPreferencesInputState()
    {
        _mombotPreferencesCaptureSingleKey = false;
        _mombotPreferencesBlankSubmitBehavior = MombotPreferencesBlankSubmitBehavior.Ignore;
        _mombotPreferencesInputPrompt = string.Empty;
        _mombotPreferencesInputBuffer = string.Empty;
        _mombotPreferencesInputHandler = null;
        _mombotPreferencesHotkeySlot = 0;
    }

    private bool TryHandleMombotPreferencesInput(byte[] bytes)
    {
        if (!_mombotPreferencesOpen)
            return false;

        if (_mombotPreferencesInputHandler != null)
            return TryHandleMombotPreferencesResponseInput(bytes);

        if (bytes.Length == 0)
            return true;

        if (bytes.Length == 1 && bytes[0] == 0x1B)
        {
            EndMombotPreferencesMenu();
            return true;
        }

        foreach (byte value in bytes)
        {
            if (value == 0x0D || value == 0x0A)
            {
                EndMombotPreferencesMenu();
                return true;
            }

            if (value < 0x20 || value > 0x7E)
                continue;

            HandleMombotPreferencesSelection(char.ToUpperInvariant((char)value));
            return true;
        }

        return true;
    }

    private bool TryHandleMombotPreferencesResponseInput(byte[] bytes)
    {
        if (!_mombotPreferencesOpen || _mombotPreferencesInputHandler == null)
            return false;

        if (bytes.Length == 0)
            return true;

        if (_mombotPreferencesCaptureSingleKey)
        {
            foreach (byte value in bytes)
            {
                if (value == 0x1B)
                {
                    CancelMombotPreferencesInput();
                    return true;
                }

                string? input = value switch
                {
                    0x08 => "\b",
                    0x09 => "\t",
                    0x0D => "\r",
                    0x0A => "\n",
                    0x7F => "\b",
                    >= 0x20 and <= 0x7E => ((char)value).ToString(),
                    _ => null,
                };

                if (input != null)
                {
                    CompleteMombotPreferencesInput(input);
                    return true;
                }
            }

            return true;
        }

        bool changed = false;
        foreach (byte value in bytes)
        {
            switch (value)
            {
                case 0x08:
                case 0x7F:
                    if (_mombotPreferencesInputBuffer.Length > 0)
                    {
                        _mombotPreferencesInputBuffer = _mombotPreferencesInputBuffer[..^1];
                        changed = true;
                    }
                    break;

                case 0x1B:
                    CancelMombotPreferencesInput();
                    return true;

                case 0x0D:
                case 0x0A:
                    CompleteMombotPreferencesInput(_mombotPreferencesInputBuffer);
                    return true;

                default:
                    if (value >= 0x20)
                    {
                        _mombotPreferencesInputBuffer += (char)value;
                        changed = true;
                    }
                    break;
            }
        }

        if (changed)
            RedrawMombotPrompt();

        return true;
    }

    private void BeginMombotPreferencesInput(
        string prompt,
        Action<string> handler,
        string initialValue = "",
        bool captureSingleKey = false,
        MombotPreferencesBlankSubmitBehavior blankSubmitBehavior = MombotPreferencesBlankSubmitBehavior.Ignore)
    {
        _mombotPreferencesCaptureSingleKey = captureSingleKey;
        _mombotPreferencesBlankSubmitBehavior = blankSubmitBehavior;
        _mombotPreferencesInputPrompt = prompt;
        // TWX-style preference edits should prompt for a fresh value rather than
        // preloading the current one into the editable buffer.
        _mombotPreferencesInputBuffer = string.Empty;
        _mombotPreferencesInputHandler = handler;
        RedrawMombotPrompt();
    }

    private void CompleteMombotPreferencesInput(string value)
    {
        Action<string>? handler = _mombotPreferencesInputHandler;
        MombotPreferencesBlankSubmitBehavior blankSubmitBehavior = _mombotPreferencesBlankSubmitBehavior;
        ClearMombotPreferencesInputState();

        if (blankSubmitBehavior == MombotPreferencesBlankSubmitBehavior.Submit || !string.IsNullOrWhiteSpace(value))
            handler?.Invoke(value);

        if (_mombotPreferencesOpen && _mombotPreferencesInputHandler == null)
            RenderMombotPreferencesPage();
    }

    private void CancelMombotPreferencesInput()
    {
        ClearMombotPreferencesInputState();
        if (_mombotPreferencesOpen)
            RenderMombotPreferencesPage();
    }

    private void HandleMombotPreferencesSelection(char selection)
    {
        switch (_mombotPreferencesPage)
        {
            case MombotPreferencesPage.General:
                HandleMombotGeneralPreferencesSelection(selection);
                break;

            case MombotPreferencesPage.GameStats:
                HandleMombotGameStatsPreferencesSelection(selection);
                break;

            case MombotPreferencesPage.Hotkeys:
                HandleMombotHotkeyPreferencesSelection(selection);
                break;

            case MombotPreferencesPage.ShipInfo:
                HandleMombotShipPreferencesSelection(selection);
                break;

            case MombotPreferencesPage.PlanetTypes:
                HandleMombotPlanetTypePreferencesSelection(selection);
                break;

            case MombotPreferencesPage.PlanetList:
                HandleMombotPlanetListPreferencesSelection(selection);
                break;

            case MombotPreferencesPage.TraderList:
                HandleMombotTraderListPreferencesSelection(selection);
                break;
        }
    }

    private void HandleMombotGeneralPreferencesSelection(char selection)
    {
        switch (selection)
        {
            case '?':
                RenderMombotPreferencesPage();
                return;

            case '>':
                _mombotPreferencesPage = MombotPreferencesPage.GameStats;
                RenderMombotPreferencesPage();
                return;

            case '<':
                _mombotPreferencesPage = MombotPreferencesPage.TraderList;
                RenderMombotPreferencesPage();
                return;

            case 'N':
                BeginMombotPreferencesInput(
                    "Bot Name",
                    value =>
                    {
                        string newBotName = (value ?? string.Empty).Replace("^", string.Empty).Replace(" ", string.Empty).Trim().ToLowerInvariant();
                        if (string.IsNullOrWhiteSpace(newBotName))
                            return;

                        PersistMombotVars(
                            newBotName,
                            "$BOT~BOT_NAME",
                            "$SWITCHBOARD~BOT_NAME",
                            "$SWITCHBOARD~bot_name",
                            "$bot~bot_name",
                            "$bot_name",
                            "$bot~name");

                        try
                        {
                            string path = ResolveMombotCurrentFilePath("$gconfig_file");
                            if (!string.IsNullOrWhiteSpace(path))
                            {
                                string? directory = Path.GetDirectoryName(path);
                                if (!string.IsNullOrWhiteSpace(directory))
                                    Directory.CreateDirectory(directory);
                                File.WriteAllText(path, newBotName + Environment.NewLine);
                            }
                        }
                        catch
                        {
                        }
                    },
                    ReadCurrentMombotVar("mombot", "$SWITCHBOARD~BOT_NAME", "$SWITCHBOARD~bot_name", "$bot~bot_name", "$bot_name"));
                return;

            case 'P':
                BeginMombotPreferencesInput(
                    "Game Password",
                    value => PersistMombotVars(value.Trim(), "$BOT~PASSWORD", "$bot~password", "$password"),
                    ReadCurrentMombotVar(string.Empty, "$BOT~PASSWORD", "$bot~password", "$password"),
                    blankSubmitBehavior: MombotPreferencesBlankSubmitBehavior.Submit);
                return;

            case 'Z':
                BeginMombotPreferencesInput(
                    "Bot Password",
                    value => PersistMombotVars(value.Trim(), "$BOT~BOT_PASSWORD", "$bot~bot_password", "$bot_password"),
                    ReadCurrentMombotVar(string.Empty, "$BOT~BOT_PASSWORD", "$bot~bot_password", "$bot_password"),
                    blankSubmitBehavior: MombotPreferencesBlankSubmitBehavior.Submit);
                return;

            case 'G':
                BeginMombotPreferencesInput(
                    "Game Letter",
                    value => PersistMombotVars(value.Trim().ToUpperInvariant(), "$BOT~LETTER", "$bot~letter", "$letter"),
                    ReadCurrentMombotVar(string.Empty, "$BOT~LETTER", "$bot~letter", "$letter"),
                    blankSubmitBehavior: MombotPreferencesBlankSubmitBehavior.Submit);
                return;

            case 'C':
                BeginMombotPreferencesInput(
                    "Login Name",
                    value => PersistMombotVars(value.Trim(), "$BOT~USERNAME", "$bot~username", "$username"),
                    ReadCurrentMombotVar(string.Empty, "$BOT~USERNAME", "$bot~username", "$username"),
                    blankSubmitBehavior: MombotPreferencesBlankSubmitBehavior.Submit);
                return;

            case '1':
                if (!IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~UNLIMITEDGAME", "$PLAYER~unlimitedGame", "$unlimitedGame")))
                {
                    BeginMombotPreferencesInput(
                        "Turn Limit",
                        value =>
                        {
                            if (int.TryParse(value.Trim(), out int turnLimit) && turnLimit >= 0 && turnLimit <= 65000)
                                PersistMombotVars(turnLimit.ToString(), "$BOT~BOT_TURN_LIMIT", "$bot~bot_turn_limit", "$bot_turn_limit");
                        },
                        ReadCurrentMombotVar("0", "$BOT~BOT_TURN_LIMIT", "$bot~bot_turn_limit", "$bot_turn_limit"));
                }
                return;

            case '3':
                PromptMombotCountPreference("Surround figs", 0, 50000, MombotCountZeroBehavior.KeepZero, "$PLAYER~surroundFigs", "$PLAYER~SURROUNDFIGS");
                return;

            case '4':
                PromptMombotCountPreference("Surround limpets", 0, 250, MombotCountZeroBehavior.KeepZero, "$PLAYER~surroundLimp", "$PLAYER~SURROUNDLIMP");
                return;

            case '5':
                PromptMombotCountPreference("Surround armids", 0, 250, MombotCountZeroBehavior.KeepZero, "$PLAYER~surroundMine", "$PLAYER~SURROUNDMINE");
                return;

            case '8':
            {
                bool shieldedOnly = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~surroundAvoidShieldedOnly"));
                bool allPlanets = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~surroundAvoidAllPlanets"));
                if (shieldedOnly)
                    PersistMombotSurroundPlanetAvoidance(allPlanets: true, shieldedOnly: false, none: false);
                else if (allPlanets)
                    PersistMombotSurroundPlanetAvoidance(allPlanets: false, shieldedOnly: false, none: true);
                else
                    PersistMombotSurroundPlanetAvoidance(allPlanets: false, shieldedOnly: true, none: false);
                RenderMombotPreferencesPage();
                return;
            }

            case '7':
                ToggleMombotBooleanPreference("$bot~autoattack", "$BOT~autoattack", "$autoattack");
                return;

            case '2':
            {
                bool defender = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~defenderCapping"));
                bool offense = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~offenseCapping", "$offenseCapping"));
                if (defender)
                {
                    PersistMombotBoolean(false, "$PLAYER~defenderCapping");
                    PersistMombotBoolean(true, "$PLAYER~offenseCapping", "$offenseCapping");
                    PersistMombotBoolean(true, "$PLAYER~cappingAliens", "$cappingAliens");
                }
                else if (offense)
                {
                    PersistMombotBoolean(false, "$PLAYER~defenderCapping");
                    PersistMombotBoolean(false, "$PLAYER~offenseCapping", "$offenseCapping");
                    PersistMombotBoolean(false, "$PLAYER~cappingAliens", "$cappingAliens");
                }
                else
                {
                    PersistMombotBoolean(true, "$PLAYER~defenderCapping");
                    PersistMombotBoolean(false, "$PLAYER~offenseCapping", "$offenseCapping");
                    PersistMombotBoolean(true, "$PLAYER~cappingAliens", "$cappingAliens");
                }

                RenderMombotPreferencesPage();
                return;
            }

            case '6':
            {
                bool offensive = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~dropOffensive"));
                bool toll = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~dropToll"));
                if (offensive)
                {
                    PersistMombotBoolean(false, "$PLAYER~dropOffensive");
                    PersistMombotBoolean(true, "$PLAYER~dropToll");
                }
                else if (toll)
                {
                    PersistMombotBoolean(false, "$PLAYER~dropOffensive");
                    PersistMombotBoolean(false, "$PLAYER~dropToll");
                }
                else
                {
                    PersistMombotBoolean(true, "$PLAYER~dropOffensive");
                    PersistMombotBoolean(false, "$PLAYER~dropToll");
                }

                RenderMombotPreferencesPage();
                return;
            }

            case '0':
                ToggleMombotBooleanPreference("$BOT~command_prompt_extras", "$command_prompt_extras");
                return;

            case 'V':
                ToggleMombotBooleanPreference("$BOT~silent_running", "$bot~silent_running", "$silent_running");
                return;

            case 'K':
                ToggleMombotBooleanPreference("$PLAYER~surround_before_hkill");
                return;

            case 'S':
                PromptMombotSectorPreference("Stardock", allowZeroReset: true, ResetMombotSpecialSector.Stardock, "$MAP~STARDOCK", "$MAP~stardock", "$BOT~STARDOCK", "$stardock");
                return;

            case 'J':
                BeginMombotPreferencesInput(
                    "Alarm List",
                    value => PersistMombotVars(value.Trim(), "$BOT~alarm_list", "$bot~alarm_list", "$alarm_list"),
                    ReadCurrentMombotVar(string.Empty, "$BOT~alarm_list", "$bot~alarm_list", "$alarm_list"),
                    blankSubmitBehavior: MombotPreferencesBlankSubmitBehavior.Submit);
                return;

            case 'X':
                PromptMombotCountPreference("Safe Ship", 0, int.MaxValue, MombotCountZeroBehavior.TreatAsUndefined, "$BOT~SAFE_SHIP", "$BOT~safe_ship", "$bot~safe_ship", "$safe_ship");
                return;

            case 'L':
                PromptMombotCountPreference("Safe Planet", 0, int.MaxValue, MombotCountZeroBehavior.TreatAsUndefined, "$BOT~SAFE_PLANET", "$BOT~safe_planet", "$bot~safe_planet", "$safe_planet");
                return;

            case 'E':
                BeginMombotPreferencesInput(
                    "Banner Interval (minutes)",
                    value =>
                    {
                        if (int.TryParse(value.Trim(), out int interval))
                            PersistMombotVars((interval > 0 ? interval : 5760).ToString(), "$BOT~echoInterval", "$echoInterval");
                    },
                    ReadCurrentMombotVar("5760", "$BOT~echoInterval", "$echoInterval"));
                return;

            case 'R':
                PromptMombotSectorPreference("Rylos", allowZeroReset: true, ResetMombotSpecialSector.Rylos, "$MAP~RYLOS", "$MAP~rylos", "$BOT~RYLOS", "$rylos");
                return;

            case 'A':
                PromptMombotSectorPreference("Alpha Centauri", allowZeroReset: true, ResetMombotSpecialSector.Alpha, "$MAP~ALPHA_CENTAURI", "$MAP~alpha_centauri", "$BOT~ALPHA_CENTAURI", "$alpha_centauri");
                return;

            case 'B':
                PromptMombotSectorPreference("Backdoor", allowZeroReset: false, ResetMombotSpecialSector.None, "$MAP~BACKDOOR", "$MAP~backdoor", "$backdoor");
                return;

            case 'H':
                PromptMombotSectorPreference("Home Sector", allowZeroReset: false, ResetMombotSpecialSector.None, "$MAP~HOME_SECTOR", "$MAP~home_sector", "$BOT~HOME_SECTOR", "$home_sector");
                return;

            case '9':
            {
                bool overwrite = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~surroundOverwrite"));
                bool passive = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~surroundPassive"));
                if (overwrite)
                {
                    PersistMombotBoolean(false, "$PLAYER~surroundOverwrite");
                    PersistMombotBoolean(true, "$PLAYER~surroundPassive");
                    PersistMombotBoolean(false, "$PLAYER~surroundNormal");
                }
                else if (passive)
                {
                    PersistMombotBoolean(false, "$PLAYER~surroundOverwrite");
                    PersistMombotBoolean(false, "$PLAYER~surroundPassive");
                    PersistMombotBoolean(true, "$PLAYER~surroundNormal");
                }
                else
                {
                    PersistMombotBoolean(true, "$PLAYER~surroundOverwrite");
                    PersistMombotBoolean(false, "$PLAYER~surroundPassive");
                    PersistMombotBoolean(false, "$PLAYER~surroundNormal");
                }

                RenderMombotPreferencesPage();
                return;
            }

            default:
                EndMombotPreferencesMenu();
                return;
        }
    }

    private void HandleMombotGameStatsPreferencesSelection(char selection)
    {
        switch (selection)
        {
            case '?':
                RenderMombotPreferencesPage();
                return;

            case '>':
                _mombotPreferencesPage = MombotPreferencesPage.Hotkeys;
                RenderMombotPreferencesPage();
                return;

            case '<':
                _mombotPreferencesPage = MombotPreferencesPage.General;
                RenderMombotPreferencesPage();
                return;

            default:
                EndMombotPreferencesMenu();
                return;
        }
    }

    private void HandleMombotHotkeyPreferencesSelection(char selection)
    {
        switch (selection)
        {
            case '?':
                RenderMombotPreferencesPage();
                return;

            case '>':
                _mombotPreferencesPage = MombotPreferencesPage.ShipInfo;
                RenderMombotPreferencesPage();
                return;

            case '<':
                _mombotPreferencesPage = MombotPreferencesPage.GameStats;
                RenderMombotPreferencesPage();
                return;
        }

        if (TryGetMombotHotkeySlotFromSelection(selection, out int slot))
        {
            PromptMombotHotkeySelection(slot);
            return;
        }

        EndMombotPreferencesMenu();
    }

    private void HandleMombotShipPreferencesSelection(char selection)
    {
        switch (selection)
        {
            case '?':
                RenderMombotPreferencesPage();
                return;

            case '<':
                _mombotPreferencesPage = MombotPreferencesPage.Hotkeys;
                RenderMombotPreferencesPage();
                return;

            case '>':
                _mombotPreferencesPage = MombotPreferencesPage.PlanetTypes;
                RenderMombotPreferencesPage();
                return;

            case '+':
            {
                int count = LoadMombotShipCatalogEntries().Count;
                _mombotPreferencesShipPageStart = count <= 10 || _mombotPreferencesShipPageStart + 10 >= count ? 1 : _mombotPreferencesShipPageStart + 10;
                RenderMombotPreferencesPage();
                return;
            }
        }

        if (TryGetMombotPagedItemOffset(selection, out int offset))
        {
            ToggleMombotShipDefender(offset);
            return;
        }

        EndMombotPreferencesMenu();
    }

    private void HandleMombotPlanetTypePreferencesSelection(char selection)
    {
        switch (selection)
        {
            case '?':
                RenderMombotPreferencesPage();
                return;

            case '<':
                _mombotPreferencesPage = MombotPreferencesPage.ShipInfo;
                RenderMombotPreferencesPage();
                return;

            case '>':
                _mombotPreferencesPage = MombotPreferencesPage.PlanetList;
                RenderMombotPreferencesPage();
                return;

            case '+':
            {
                int count = LoadMombotPlanetCatalogEntries().Count;
                _mombotPreferencesPlanetTypePageStart = count <= 10 || _mombotPreferencesPlanetTypePageStart + 10 > count ? 1 : _mombotPreferencesPlanetTypePageStart + 10;
                RenderMombotPreferencesPage();
                return;
            }

            case 'K':
                BeginMombotPreferencesInput(
                    "Keeper Planet Slot (0-9)",
                    value =>
                    {
                        if (string.IsNullOrEmpty(value))
                            return;
                        char key = char.ToUpperInvariant(value[0]);
                        if (TryGetMombotPagedItemOffset(key, out int toggleOffset))
                            ToggleMombotPlanetKeeper(toggleOffset);
                    },
                    captureSingleKey: true);
                return;
        }

        if (TryGetMombotPagedItemOffset(selection, out int offset))
        {
            PromptMombotPlanetTypeEdit(offset);
            return;
        }

        EndMombotPreferencesMenu();
    }

    private void HandleMombotPlanetListPreferencesSelection(char selection)
    {
        switch (selection)
        {
            case '?':
                RenderMombotPreferencesPage();
                return;

            case '<':
                _mombotPreferencesPage = MombotPreferencesPage.PlanetTypes;
                RenderMombotPreferencesPage();
                return;

            case '>':
                _mombotPreferencesPage = MombotPreferencesPage.TraderList;
                RenderMombotPreferencesPage();
                return;

            case '+':
                _mombotPreferencesPlanetListCursor = _mombotPreferencesPlanetListHasMore ? _mombotPreferencesPlanetListNextCursor : 2;
                RenderMombotPreferencesPage();
                return;

            default:
                EndMombotPreferencesMenu();
                return;
        }
    }

    private void HandleMombotTraderListPreferencesSelection(char selection)
    {
        switch (selection)
        {
            case '?':
                RenderMombotPreferencesPage();
                return;

            case '<':
                _mombotPreferencesPage = MombotPreferencesPage.PlanetList;
                RenderMombotPreferencesPage();
                return;

            case '>':
                _mombotPreferencesPage = MombotPreferencesPage.General;
                RenderMombotPreferencesPage();
                return;

            case '+':
                _mombotPreferencesTraderListCursor = _mombotPreferencesTraderListHasMore ? _mombotPreferencesTraderListNextCursor : 2;
                RenderMombotPreferencesPage();
                return;

            default:
                EndMombotPreferencesMenu();
                return;
        }
    }

    private void RenderMombotPreferencesPage()
    {
        if (!_mombotPreferencesOpen)
            return;

        var body = new System.Text.StringBuilder();
        body.Append("\x1b[2J\x1b[H");

        switch (_mombotPreferencesPage)
        {
            case MombotPreferencesPage.General:
                BuildMombotGeneralPreferencesPage(body);
                break;

            case MombotPreferencesPage.GameStats:
                BuildMombotGameStatsPreferencesPage(body);
                break;

            case MombotPreferencesPage.Hotkeys:
                BuildMombotHotkeyPreferencesPage(body);
                break;

            case MombotPreferencesPage.ShipInfo:
                BuildMombotShipPreferencesPage(body);
                break;

            case MombotPreferencesPage.PlanetTypes:
                BuildMombotPlanetTypePreferencesPage(body);
                break;

            case MombotPreferencesPage.PlanetList:
                BuildMombotPlanetListPreferencesPage(body);
                break;

            case MombotPreferencesPage.TraderList:
                BuildMombotTraderListPreferencesPage(body);
                break;
        }

        _parser.Feed(body.ToString());
        _buffer.Dirty = true;
        RedrawMombotPrompt();
    }

    private void BuildMombotGeneralPreferencesPage(System.Text.StringBuilder body)
    {
        string botName = ReadCurrentMombotVar("mombot", "$SWITCHBOARD~BOT_NAME", "$SWITCHBOARD~bot_name", "$bot~bot_name", "$bot_name");
        string loginPassword = ReadCurrentMombotVar(string.Empty, "$BOT~PASSWORD", "$bot~password", "$password");
        string botPassword = ReadCurrentMombotVar(string.Empty, "$BOT~BOT_PASSWORD", "$bot~bot_password", "$bot_password");
        string loginName = ReadCurrentMombotVar(string.Empty, "$BOT~USERNAME", "$bot~username", "$username");
        string turnLimit = ReadCurrentMombotVar("0", "$BOT~BOT_TURN_LIMIT", "$bot~bot_turn_limit", "$bot_turn_limit");
        string captureMode = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~defenderCapping"))
            ? "Using defense"
            : IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~offenseCapping", "$offenseCapping"))
                ? "Using offense"
                : "Don't attack";
        string figType = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~dropOffensive"))
            ? "Offensive"
            : IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~dropToll"))
                ? "Toll"
                : "Defensive";
        string avoidPlanets = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~surroundAvoidShieldedOnly"))
            ? "Shielded"
            : IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~surroundAvoidAllPlanets"))
                ? "All"
                : "None";
        string surroundType = IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~surroundOverwrite"))
            ? "All Sectors"
            : IsMombotTruthy(ReadCurrentMombotVar("0", "$PLAYER~surroundPassive"))
                ? "Passive"
                : "Normal";
        string alarmList = ReadCurrentMombotVar(string.Empty, "$BOT~alarm_list", "$bot~alarm_list", "$alarm_list");
        string stardockDisplay = ReadCurrentMombotSectorVar(FormatMombotSector(_sessionDb?.DBHeader.StarDock), "$STARDOCK", "$MAP~STARDOCK", "$MAP~stardock", "$BOT~STARDOCK");
        string backdoorDisplay = ReadCurrentMombotSectorVar("0", "$MAP~BACKDOOR", "$MAP~backdoor");
        string rylosDisplay = ReadCurrentMombotSectorVar(FormatMombotSector(_sessionDb?.DBHeader.Rylos), "$MAP~RYLOS", "$MAP~rylos", "$BOT~RYLOS");
        string alphaDisplay = ReadCurrentMombotSectorVar(FormatMombotSector(_sessionDb?.DBHeader.AlphaCentauri), "$MAP~ALPHA_CENTAURI", "$MAP~alpha_centauri", "$BOT~ALPHA_CENTAURI");
        string homeDisplay = ReadCurrentMombotSectorVar("0", "$MAP~HOME_SECTOR", "$MAP~home_sector", "$BOT~HOME_SECTOR");

        int totalWidth = GetMombotPreferencesLayoutWidth();
        int columnGap = totalWidth >= 104 ? 6 : 4;
        int columnWidth = Math.Max(36, (totalWidth - columnGap) / 2);

        List<MombotPreferencesDisplayCell> leftColumn =
        [
            BuildMombotPreferencesSectionCell("General Info", columnWidth),
            BuildMombotPreferencesKeyValueCell("C", "Login Name:", loginName),
            BuildMombotPreferencesKeyValueCell("P", "Login Password", loginPassword),
            BuildMombotPreferencesKeyValueCell("N", "Bot Name", botName),
            BuildMombotPreferencesKeyValueCell("Z", "Bot Password", botPassword),
            BuildMombotPreferencesKeyValueCell("G", "Game Letter:", ReadCurrentMombotVar(string.Empty, "$BOT~LETTER", "$bot~letter", "$letter")),
            BuildMombotPreferencesKeyValueCell("E", "Banner Interval:", ReadCurrentMombotVar("5760", "$BOT~echoInterval", "$echoInterval") + " Minutes"),
            BuildMombotPreferencesKeyValueCell("1", "Turn Limit:", turnLimit),
            BuildMombotPreferencesKeyValueCell("0", "MSL/Busted Prompt", FormatMombotBoolDisplay(ReadCurrentMombotVar("0", "$BOT~command_prompt_extras", "$command_prompt_extras"))),
            BuildMombotPreferencesKeyValueCell("V", "Silent Mode:", FormatMombotBoolDisplay(ReadCurrentMombotVar("0", "$BOT~silent_running", "$bot~silent_running", "$silent_running"))),
            BuildMombotPreferencesSectionCell("Capture Options", columnWidth),
            BuildMombotPreferencesKeyValueCell("2", "Alien Ships:", captureMode),
            BuildMombotPreferencesSectionCell("Current Ship Stats", columnWidth),
            BuildMombotPreferencesStatCell("Offensive Odds:", ReadCurrentMombotVar("0", "$SHIP~SHIP_OFFENSIVE_ODDS")),
            BuildMombotPreferencesStatCell("Max Attack:", ReadCurrentMombotVar("0", "$SHIP~SHIP_MAX_ATTACK")),
            BuildMombotPreferencesStatCell("Max Fighters:", ReadCurrentMombotVar("0", "$SHIP~SHIP_FIGHTERS_MAX")),
        ];

        List<MombotPreferencesDisplayCell> rightColumn =
        [
            BuildMombotPreferencesSectionCell("Gridding/Attack Options", columnWidth),
            BuildMombotPreferencesKeyValueCell("3", "Figs to drop:", ReadCurrentMombotVar("0", "$PLAYER~surroundFigs", "$PLAYER~SURROUNDFIGS")),
            BuildMombotPreferencesKeyValueCell("4", "Limps to drop:", ReadCurrentMombotVar("0", "$PLAYER~surroundLimp", "$PLAYER~SURROUNDLIMP")),
            BuildMombotPreferencesKeyValueCell("5", "Armids to drop:", ReadCurrentMombotVar("0", "$PLAYER~surroundMine", "$PLAYER~SURROUNDMINE")),
            BuildMombotPreferencesKeyValueCell("6", "Fig Type:", figType),
            BuildMombotPreferencesKeyValueCell("7", "Auto Kill Mode?", FormatMombotBoolDisplay(ReadCurrentMombotVar("0", "$bot~autoattack", "$BOT~autoattack", "$autoattack"))),
            BuildMombotPreferencesKeyValueCell("8", "Avoid Planets?", avoidPlanets),
            BuildMombotPreferencesKeyValueCell("9", "Surround type?", surroundType),
            BuildMombotPreferencesKeyValueCell("K", "Surround HKILL?", FormatMombotBoolDisplay(ReadCurrentMombotVar("0", "$PLAYER~surround_before_hkill"))),
            BuildMombotPreferencesKeyValueCell("J", "Alarm List", string.IsNullOrWhiteSpace(alarmList) ? "None" : "Active"),
            BuildMombotPreferencesSectionCell("Location Variables", columnWidth),
            BuildMombotPreferencesLocationCell("S", "Stardock", "S", FormatMombotDefinedSectorDisplay(stardockDisplay)),
            BuildMombotPreferencesLocationCell("B", "Backdoor", "B", FormatMombotDefinedSectorDisplay(backdoorDisplay)),
            BuildMombotPreferencesLocationCell("R", "Rylos", "R", FormatMombotDefinedSectorDisplay(rylosDisplay)),
            BuildMombotPreferencesLocationCell("A", "Alpha", "A", FormatMombotDefinedSectorDisplay(alphaDisplay)),
            BuildMombotPreferencesLocationCell("H", "Home Sector", "H", FormatMombotDefinedSectorDisplay(homeDisplay)),
            BuildMombotPreferencesLocationCell("X", "Safe Ship", "X", FormatMombotDefinedSectorDisplay(ReadCurrentMombotVar("0", "$BOT~SAFE_SHIP", "$BOT~safe_ship", "$bot~safe_ship", "$safe_ship"))),
            BuildMombotPreferencesLocationCell("L", "Safe Planet", "L", FormatMombotDefinedSectorDisplay(ReadCurrentMombotVar("0", "$BOT~SAFE_PLANET", "$BOT~safe_planet", "$bot~safe_planet", "$safe_planet"))),
        ];

        body.Append("\r\n");
        AppendMombotPreferencesTwoColumnCells(body, leftColumn, rightColumn, columnWidth, columnGap);
        body.Append("\r\n");
        AppendMombotPreferencesStyledFooter(body, "[<] Trader List", "Game Stats [>]", totalWidth: totalWidth);
    }

    private void BuildMombotGameStatsPreferencesPage(System.Text.StringBuilder body)
    {
        string serverMaxCommands = ReadCurrentMombotVar("0", "$GAME~MAX_COMMANDS", "$MAX_COMMANDS");

        int totalWidth = GetMombotPreferencesLayoutWidth();
        int columnGap = totalWidth >= 104 ? 6 : 4;
        int columnWidth = Math.Max(36, (totalWidth - columnGap) / 2);

        List<MombotPreferencesDisplayCell> leftColumn =
        [
            BuildMombotPreferencesSectionCell("Hardware / Dock Costs", columnWidth),
            BuildMombotPreferencesStatCell("Atomic Detonators:", ReadCurrentMombotVar("0", "$GAME~ATOMIC_COST", "$ATOMIC_COST"), 24),
            BuildMombotPreferencesStatCell("Marker Beacons:", ReadCurrentMombotVar("0", "$GAME~BEACON_COST", "$BEACON_COST"), 24),
            BuildMombotPreferencesStatCell("Corbomite Devices:", ReadCurrentMombotVar("0", "$GAME~CORBO_COST", "$CORBO_COST"), 24),
            BuildMombotPreferencesStatCell("Cloaking Devices:", ReadCurrentMombotVar("0", "$GAME~CLOAK_COST", "$CLOAK_COST"), 24),
            BuildMombotPreferencesStatCell("Subspace Ether:", ReadCurrentMombotVar("0", "$GAME~PROBE_COST", "$PROBE_COST"), 24),
            BuildMombotPreferencesStatCell("Planet Scanners:", ReadCurrentMombotVar("0", "$GAME~PLANET_SCANNER_COST", "$PLANET_SCANNER_COST"), 24),
            BuildMombotPreferencesStatCell("Limpet Mines:", ReadCurrentMombotVar("0", "$GAME~LIMPET_COST", "$LIMPET_REMOVAL_COST"), 24),
            BuildMombotPreferencesStatCell("Space Mines:", ReadCurrentMombotVar("0", "$GAME~ARMID_COST", "$ARMID_COST"), 24),
            BuildMombotPreferencesStatCell("Photon Missiles:", IsMombotTruthy(ReadCurrentMombotVar("0", "$GAME~PHOTONS_ENABLED", "$PHOTONS_ENABLED")) ? ReadCurrentMombotVar("0", "$GAME~PHOTON_COST", "$PHOTON_COST") : "Disabled", 24),
            BuildMombotPreferencesSectionCell("Scanner / Ship Costs", columnWidth),
            BuildMombotPreferencesStatCell("Holographic Scan:", ReadCurrentMombotVar("0", "$GAME~HOLO_COST", "$HOLO_COST"), 24),
            BuildMombotPreferencesStatCell("Density Scan:", ReadCurrentMombotVar("0", "$GAME~DENSITY_COST", "$DENSITY_COST"), 24),
            BuildMombotPreferencesStatCell("Mine Disruptors:", ReadCurrentMombotVar("0", "$GAME~DISRUPTOR_COST", "$DISRUPTOR_COST"), 24),
            BuildMombotPreferencesStatCell("Genesis Torps:", ReadCurrentMombotVar("0", "$GAME~GENESIS_COST", "$GENESIS_COST"), 24),
            BuildMombotPreferencesStatCell("TransWarp I:", ReadCurrentMombotVar("0", "$GAME~TWARPI_COST", "$TWARPI_COST"), 24),
            BuildMombotPreferencesStatCell("TransWarp II:", ReadCurrentMombotVar("0", "$GAME~TWARPII_COST", "$TWARPII_COST"), 24),
            BuildMombotPreferencesStatCell("Psychic Probes:", ReadCurrentMombotVar("0", "$GAME~PSYCHIC_COST", "$PSYCHIC_COST"), 24),
            BuildMombotPreferencesStatCell("Limpet Removal:", ReadCurrentMombotVar("0", "$GAME~LIMPET_REMOVAL_COST", "$LIMPET_REMOVAL_COST"), 24),
        ];

        List<MombotPreferencesDisplayCell> rightColumn =
        [
            BuildMombotPreferencesSectionCell("Server / Trade Rules", columnWidth),
            BuildMombotPreferencesStatCell("Server Max Cmds:", serverMaxCommands == "0" ? "Unlimited" : serverMaxCommands, 24),
            BuildMombotPreferencesStatCell("Gold Enabled:", FormatMombotBoolDisplay(ReadCurrentMombotVar("0", "$GAME~goldEnabled", "$goldEnabled")), 24),
            BuildMombotPreferencesStatCell("MBBS Mode:", FormatMombotBoolDisplay(ReadCurrentMombotVar("0", "$GAME~mbbs", "$mbbs")), 24),
            BuildMombotPreferencesStatCell("Multiple Photons:", IsMombotTruthy(ReadCurrentMombotVar("0", "$GAME~PHOTONS_ENABLED", "$PHOTONS_ENABLED")) ? FormatMombotBoolDisplay(ReadCurrentMombotVar("0", "$GAME~MULTIPLE_PHOTONS", "$MULTIPLE_PHOTONS")) : "Disabled", 24),
            BuildMombotPreferencesStatCell("Colonists / Day:", ReadCurrentMombotVar("0", "$GAME~colonist_regen", "$colonist_regen"), 24),
            BuildMombotPreferencesStatCell("Planet Trade:", ReadCurrentMombotVar("0", "$GAME~ptradesetting", "$ptradesetting") + "%", 24),
            BuildMombotPreferencesStatCell("Steal Factor:", ReadCurrentMombotVar("0", "$GAME~STEAL_FACTOR", "$steal_factor"), 24),
            BuildMombotPreferencesStatCell("Rob Factor:", ReadCurrentMombotVar("0", "$GAME~rob_factor", "$rob_factor"), 24),
            BuildMombotPreferencesStatCell("Bust Clear Days:", ReadCurrentMombotVar("0", "$GAME~CLEAR_BUST_DAYS", "$CLEAR_BUST_DAYS"), 24),
            BuildMombotPreferencesSectionCell("Port / Universe Rules", columnWidth),
            BuildMombotPreferencesStatCell("Port Maximum:", ReadCurrentMombotVar("0", "$GAME~PORT_MAX", "$port_max"), 24),
            BuildMombotPreferencesStatCell("Port Prod Rate:", ReadCurrentMombotVar("0", "$GAME~PRODUCTION_RATE", "$PRODUCTION_RATE") + "%", 24),
            BuildMombotPreferencesStatCell("Port Regen Max:", ReadCurrentMombotVar("0", "$GAME~PRODUCTION_REGEN", "$PRODUCTION_REGEN") + "%", 24),
            BuildMombotPreferencesStatCell("Nav Haz Loss:", ReadCurrentMombotVar("0", "$GAME~DEBRIS_LOSS", "$DEBRIS_LOSS") + "%", 24),
            BuildMombotPreferencesStatCell("Radiation Life:", ReadCurrentMombotVar("0", "$GAME~RADIATION_LIFETIME", "$RADIATION_LIFETIME"), 24),
        ];

        body.Append("\r\n");
        AppendMombotPreferencesTwoColumnCells(body, leftColumn, rightColumn, columnWidth, columnGap);
        body.Append("\r\n");
        AppendMombotPreferencesStyledFooter(body, "[<] Preferences", "Hot Keys [>]", totalWidth: totalWidth);
    }

    private void BuildMombotHotkeyPreferencesPage(System.Text.StringBuilder body)
    {
        MombotHotkeyConfigData config = LoadMombotHotkeyConfigData();
        int totalWidth = GetMombotPreferencesLayoutWidth();
        int columnGap = totalWidth >= 104 ? 6 : 4;
        int columnWidth = Math.Max(36, (totalWidth - columnGap) / 2);

        List<MombotPreferencesDisplayCell> leftColumn =
        [
            BuildMombotPreferencesSectionCell("Standard Hot Keys", columnWidth),
        ];

        List<MombotPreferencesDisplayCell> rightColumn =
        [
            BuildMombotPreferencesSectionCell("Custom Hot Keys", columnWidth),
        ];

        for (int slot = 1; slot <= 17; slot++)
        {
            string title = GetMombotHotkeySlotTitle(slot, config.CustomCommands[Math.Min(slot - 1, config.CustomCommands.Length - 1)]);
            string keyValue = slot <= config.CustomKeys.Length ? config.CustomKeys[slot - 1] : "0";
            leftColumn.Add(BuildMombotPreferencesHotkeyCell(GetMombotHotkeySlotLabel(slot), title, FormatMombotHotkeyDisplay(keyValue)));
        }

        for (int slot = 18; slot <= 33; slot++)
        {
            string title = GetMombotHotkeySlotTitle(slot, config.CustomCommands[Math.Min(slot - 1, config.CustomCommands.Length - 1)]);
            string keyValue = slot <= config.CustomKeys.Length ? config.CustomKeys[slot - 1] : "0";
            rightColumn.Add(BuildMombotPreferencesHotkeyCell(GetMombotHotkeySlotLabel(slot), title, FormatMombotHotkeyDisplay(keyValue)));
        }

        body.Append("\r\n");
        AppendMombotPreferencesTwoColumnCells(body, leftColumn, rightColumn, columnWidth, columnGap);
        body.Append("\r\n");
        AppendMombotPreferencesStyledFooter(body, "[<] Game Stats", "Ship Info [>]", "Choose a slot to rebind, any other key exits", totalWidth);
    }

    private void BuildMombotShipPreferencesPage(System.Text.StringBuilder body)
    {
        AppendMombotPreferencesHeader(body, "Preferences", "Known Ship Information");

        List<MombotShipCatalogEntry> ships = LoadMombotShipCatalogEntries();
        if (ships.Count == 0)
        {
            body.Append("No ship catalog file is available.\r\n");
        }
        else
        {
            int start = Math.Clamp(_mombotPreferencesShipPageStart, 1, ships.Count);
            int count = Math.Min(10, ships.Count - start + 1);
            for (int offset = 0; offset < count; offset++)
            {
                MombotShipCatalogEntry ship = ships[start + offset - 1];
                string label = offset.ToString();
                string value = $"Def {ship.DefOdds} Off {ship.OffOdds} TPW {ship.Tpw} Bonus {(ship.Defender ? "Yes" : "No")} Shields {ship.Shields} Figs {ship.MaxFighters}";
                AppendMombotPreferencesEntry(body, label, ship.Name, value);
            }
        }

        AppendMombotPreferencesFooter(body, "[>] Planet Types", "[<] Hot Keys", "[+] More Ships, 0-9 toggles defender, any other key exits");
    }

    private void BuildMombotPlanetTypePreferencesPage(System.Text.StringBuilder body)
    {
        AppendMombotPreferencesHeader(body, "Preferences", "Planet Type Information");

        List<MombotPlanetCatalogEntry> planets = LoadMombotPlanetCatalogEntries();
        if (planets.Count == 0)
        {
            body.Append("No planet catalog file is available.\r\n");
        }
        else
        {
            int start = Math.Clamp(_mombotPreferencesPlanetTypePageStart, 1, planets.Count);
            int count = Math.Min(10, planets.Count - start + 1);
            for (int offset = 0; offset < count; offset++)
            {
                MombotPlanetCatalogEntry planet = planets[start + offset - 1];
                string label = offset.ToString();
                string value = $"Fuel {planet.FuelMin}-{planet.FuelMax} Org {planet.OrgMin}-{planet.OrgMax} Eq {planet.EquipMin}-{planet.EquipMax} Keeper {(planet.Keeper ? "Yes" : "No")}";
                AppendMombotPreferencesEntry(body, label, planet.Name, value);
            }
        }

        AppendMombotPreferencesFooter(body, "[>] Planet List", "[<] Ship Info", "[+] More Planets, [K] toggle keeper, 0-9 edits, any other key exits");
    }

    private void BuildMombotPlanetListPreferencesPage(System.Text.StringBuilder body)
    {
        AppendMombotPreferencesHeader(body, "Preferences", "Known Planet List");

        List<string> lines = CollectMombotPlanetListPage(_mombotPreferencesPlanetListCursor, out int nextCursor, out bool hasMore);
        _mombotPreferencesPlanetListNextCursor = nextCursor;
        _mombotPreferencesPlanetListHasMore = hasMore;

        if (lines.Count == 0)
            body.Append("[End of List]\r\n");
        else
            foreach (string line in lines)
                body.Append(line).Append("\r\n");

        AppendMombotPreferencesFooter(body, "[>] Trader List", "[<] Planet Types", hasMore ? "[+] More Planets, any other key exits" : "Any other key exits");
    }

    private void BuildMombotTraderListPreferencesPage(System.Text.StringBuilder body)
    {
        AppendMombotPreferencesHeader(body, "Preferences", "Trader List");

        List<string> lines = CollectMombotTraderListPage(_mombotPreferencesTraderListCursor, out int nextCursor, out bool hasMore);
        _mombotPreferencesTraderListNextCursor = nextCursor;
        _mombotPreferencesTraderListHasMore = hasMore;

        if (lines.Count == 0)
            body.Append("[End of List]\r\n");
        else
            foreach (string line in lines)
                body.Append(line).Append("\r\n");

        AppendMombotPreferencesFooter(body, "[>] Preferences", "[<] Planet List", hasMore ? "[+] More Traders, any other key exits" : "Any other key exits");
    }

    private enum MombotCountZeroBehavior
    {
        KeepZero,
        TreatAsUndefined,
    }

    private void PromptMombotCountPreference(
        string prompt,
        int minValue,
        int maxValue,
        MombotCountZeroBehavior zeroBehavior = MombotCountZeroBehavior.KeepZero,
        params string[] names)
    {
        BeginMombotPreferencesInput(
            prompt,
            value =>
            {
                if (!int.TryParse(value.Trim(), out int count))
                    return;

                if (count < minValue || count > maxValue)
                    return;

                if (count == 0 && zeroBehavior == MombotCountZeroBehavior.TreatAsUndefined)
                {
                    PersistMombotVars("0", names);
                    return;
                }

                PersistMombotVars(count.ToString(), names);
            },
            ReadCurrentMombotVar(minValue.ToString(), names));
    }

    private enum ResetMombotSpecialSector
    {
        None,
        Stardock,
        Rylos,
        Alpha,
    }

    private void PromptMombotSectorPreference(string prompt, bool allowZeroReset, ResetMombotSpecialSector resetType, params string[] names)
    {
        string currentValue = resetType switch
        {
            ResetMombotSpecialSector.Stardock => ReadCurrentMombotSectorVar(
                FormatMombotSector(_sessionDb?.DBHeader.StarDock),
                "$STARDOCK",
                "$MAP~STARDOCK",
                "$MAP~stardock",
                "$BOT~STARDOCK"),
            ResetMombotSpecialSector.Rylos => ReadCurrentMombotSectorVar(
                FormatMombotSector(_sessionDb?.DBHeader.Rylos),
                "$MAP~RYLOS",
                "$MAP~rylos",
                "$BOT~RYLOS"),
            ResetMombotSpecialSector.Alpha => ReadCurrentMombotSectorVar(
                FormatMombotSector(_sessionDb?.DBHeader.AlphaCentauri),
                "$MAP~ALPHA_CENTAURI",
                "$MAP~alpha_centauri",
                "$BOT~ALPHA_CENTAURI"),
            _ => ReadCurrentMombotSectorVar("0", names),
        };

        BeginMombotPreferencesInput(
            prompt,
            value =>
            {
                if (!int.TryParse(value.Trim(), out int sector))
                    return;

                int maxSector = _sessionDb?.DBHeader.Sectors ?? Math.Max(1, _state.Sector);
                if (sector == 0 && allowZeroReset)
                {
                    string resetValue = resetType switch
                    {
                        ResetMombotSpecialSector.Stardock => FormatMombotSector(_sessionDb?.DBHeader.StarDock),
                        ResetMombotSpecialSector.Rylos => FormatMombotSector(_sessionDb?.DBHeader.Rylos),
                        ResetMombotSpecialSector.Alpha => FormatMombotSector(_sessionDb?.DBHeader.AlphaCentauri),
                        _ => "0",
                    };
                    PersistMombotVars(resetValue, names);
                    return;
                }

                if (sector >= 1 && sector <= maxSector)
                    PersistMombotVars(sector.ToString(), names);
            },
            currentValue);
    }

    private void PersistMombotSurroundPlanetAvoidance(bool allPlanets, bool shieldedOnly, bool none)
    {
        PersistMombotBoolean(shieldedOnly, "$PLAYER~surroundAvoidShieldedOnly");
        PersistMombotBoolean(allPlanets, "$PLAYER~surroundAvoidAllPlanets");
        PersistMombotBoolean(none, "$PLAYER~surroundDontAvoid");
    }

    private void ToggleMombotBooleanPreference(params string[] names)
    {
        bool current = IsMombotTruthy(ReadCurrentMombotVar("0", names));
        PersistMombotBoolean(!current, names);
        RenderMombotPreferencesPage();
    }

    private void PromptMombotHotkeySelection(int slot)
    {
        _mombotPreferencesHotkeySlot = slot;
        MombotHotkeyConfigData config = LoadMombotHotkeyConfigData();
        string slotName = GetMombotHotkeySlotTitle(slot, config.CustomCommands[slot - 1]);
        BeginMombotPreferencesInput(
            $"New Hotkey For {slotName}",
            value => CompleteMombotHotkeySelection(slot, value),
            captureSingleKey: true);
    }

    private void CompleteMombotHotkeySelection(int slot, string value)
    {
        if (string.IsNullOrEmpty(value))
            return;

        char selectedKey = value[0];
        int lower = char.ToLowerInvariant(selectedKey);
        int upper = char.ToUpperInvariant(selectedKey);
        if ((lower >= '0' && lower <= '9') || selectedKey == '?')
        {
            PublishMombotLocalMessage("Hotkeys cannot use digits or '?'.");
            return;
        }

        MombotHotkeyConfigData config = LoadMombotHotkeyConfigData();
        string[] hotkeys = config.Hotkeys.ToArray();
        string[] customKeys = config.CustomKeys.ToArray();
        string[] customCommands = config.CustomCommands.ToArray();
        string slotValue = slot.ToString();

        if (!CanBindMombotHotkeyCode(hotkeys, lower, slotValue) || !CanBindMombotHotkeyCode(hotkeys, upper, slotValue))
        {
            PublishMombotLocalMessage("Hot key already bound to another function.");
            return;
        }

        string existingKey = customKeys[slot - 1];
        if (!string.IsNullOrEmpty(existingKey))
        {
            int existingLower = char.ToLowerInvariant(existingKey[0]);
            int existingUpper = char.ToUpperInvariant(existingKey[0]);
            ClearMombotHotkeyCode(hotkeys, existingLower, slotValue);
            ClearMombotHotkeyCode(hotkeys, existingUpper, slotValue);
        }

        SetMombotHotkeyCode(hotkeys, lower, slotValue);
        SetMombotHotkeyCode(hotkeys, upper, slotValue);
        customKeys[slot - 1] = selectedKey.ToString();

        if (slot > 17)
        {
            string currentCommand = customCommands[slot - 1] == "0" ? string.Empty : customCommands[slot - 1];
            BeginMombotPreferencesInput(
                $"Command For {GetMombotHotkeySlotLabel(slot)}",
                command =>
                {
                    customCommands[slot - 1] = string.IsNullOrWhiteSpace(command) ? "0" : command.Trim();
                    WriteMombotHotkeyConfig(new MombotHotkeyConfigData(hotkeys, customKeys, customCommands));
                },
                currentCommand,
                blankSubmitBehavior: MombotPreferencesBlankSubmitBehavior.Submit);
            return;
        }

        WriteMombotHotkeyConfig(new MombotHotkeyConfigData(hotkeys, customKeys, customCommands));
    }

    private void ToggleMombotShipDefender(int pageOffset)
    {
        List<MombotShipCatalogEntry> ships = LoadMombotShipCatalogEntries();
        int index = _mombotPreferencesShipPageStart + pageOffset - 1;
        if (index < 0 || index >= ships.Count)
            return;

        MombotShipCatalogEntry ship = ships[index];
        ships[index] = ship with { Defender = !ship.Defender };
        WriteMombotShipCatalogEntries(ships);
        RenderMombotPreferencesPage();
    }

    private void ToggleMombotPlanetKeeper(int pageOffset)
    {
        List<MombotPlanetCatalogEntry> planets = LoadMombotPlanetCatalogEntries();
        int index = _mombotPreferencesPlanetTypePageStart + pageOffset - 1;
        if (index < 0 || index >= planets.Count)
            return;

        MombotPlanetCatalogEntry planet = planets[index];
        planets[index] = planet with { Keeper = !planet.Keeper };
        WriteMombotPlanetCatalogEntries(planets);
        RenderMombotPreferencesPage();
    }

    private void PromptMombotPlanetTypeEdit(int pageOffset)
    {
        List<MombotPlanetCatalogEntry> planets = LoadMombotPlanetCatalogEntries();
        int index = _mombotPreferencesPlanetTypePageStart + pageOffset - 1;
        if (index < 0 || index >= planets.Count)
            return;

        MombotPlanetCatalogEntry original = planets[index];
        string[] values =
        {
            original.FuelMin,
            original.FuelMax,
            original.OrgMin,
            original.OrgMax,
            original.EquipMin,
            original.EquipMax,
        };

        string[] prompts =
        {
            $"Min Fuel For {original.Name}",
            $"Max Fuel For {original.Name}",
            $"Min Organics For {original.Name}",
            $"Max Organics For {original.Name}",
            $"Min Equipment For {original.Name}",
            $"Max Equipment For {original.Name}",
        };

        void PromptField(int fieldIndex)
        {
            if (fieldIndex >= values.Length)
            {
                BeginMombotPreferencesInput(
                    $"Keeper Planet {original.Name} (Y/N)",
                    keeper =>
                    {
                        bool isKeeper = keeper.Length > 0 && char.ToUpperInvariant(keeper[0]) == 'Y';
                        planets[index] = original with
                        {
                            FuelMin = values[0],
                            FuelMax = values[1],
                            OrgMin = values[2],
                            OrgMax = values[3],
                            EquipMin = values[4],
                            EquipMax = values[5],
                            Keeper = isKeeper,
                        };
                        WriteMombotPlanetCatalogEntries(planets);
                    },
                    captureSingleKey: true);
                return;
            }

            BeginMombotPreferencesInput(
                prompts[fieldIndex],
                response =>
                {
                    if (!int.TryParse(response.Trim(), out _))
                        return;
                    values[fieldIndex] = response.Trim();
                    PromptField(fieldIndex + 1);
                },
                values[fieldIndex]);
        }

        PromptField(0);
    }

    private List<string> CollectMombotPlanetListPage(int startSector, out int nextCursor, out bool hasMore)
    {
        var results = new List<string>();
        int sectors = _sessionDb?.DBHeader.Sectors ?? 0;
        if (_sessionDb == null || sectors <= 0)
        {
            nextCursor = 2;
            hasMore = false;
            return results;
        }

        int index = Math.Max(2, startSector);
        for (; index <= sectors && results.Count < 3; index++)
        {
            Core.SectorData? sector = _sessionDb.GetSector(index);
            if (sector == null || sector.PlanetNames.Count == 0 || IsMombotBubbleSector(sector))
                continue;

            results.Add($"Sector {sector.Number}: {string.Join(", ", sector.PlanetNames)}");
        }

        hasMore = false;
        nextCursor = 2;
        for (int probe = index; probe <= sectors; probe++)
        {
            Core.SectorData? sector = _sessionDb.GetSector(probe);
            if (sector != null && sector.PlanetNames.Count > 0 && !IsMombotBubbleSector(sector))
            {
                hasMore = true;
                nextCursor = probe;
                break;
            }
        }

        return results;
    }

    private List<string> CollectMombotTraderListPage(int startSector, out int nextCursor, out bool hasMore)
    {
        var results = new List<string>();
        int sectors = _sessionDb?.DBHeader.Sectors ?? 0;
        if (_sessionDb == null || sectors <= 0)
        {
            nextCursor = 2;
            hasMore = false;
            return results;
        }

        int index = Math.Max(2, startSector);
        for (; index <= sectors && results.Count < 3; index++)
        {
            Core.SectorData? sector = _sessionDb.GetSector(index);
            if (sector == null || sector.Traders.Count == 0)
                continue;

            string traders = string.Join(", ", sector.Traders.Select(trader => trader.Name));
            results.Add($"Sector {sector.Number}: {traders}");
        }

        hasMore = false;
        nextCursor = 2;
        for (int probe = index; probe <= sectors; probe++)
        {
            Core.SectorData? sector = _sessionDb.GetSector(probe);
            if (sector != null && sector.Traders.Count > 0)
            {
                hasMore = true;
                nextCursor = probe;
                break;
            }
        }

        return results;
    }

    private List<MombotShipCatalogEntry> LoadMombotShipCatalogEntries()
    {
        string filePath = ResolveMombotCurrentFilePath("$SHIP~cap_file");
        var ships = new List<MombotShipCatalogEntry>();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return ships;

        foreach (string line in File.ReadLines(filePath))
        {
            if (TryParseMombotCatalogLine(line, 9, out string[] fields, out string name))
            {
                ships.Add(new MombotShipCatalogEntry(
                    name,
                    fields[0],
                    fields[1],
                    fields[2],
                    fields[3],
                    fields[4],
                    fields[5],
                    fields[6],
                    fields[7],
                    IsMombotTruthy(fields[8])));
            }
        }

        return ships;
    }

    private void WriteMombotShipCatalogEntries(IReadOnlyList<MombotShipCatalogEntry> ships)
    {
        string capFile = ResolveMombotCurrentFilePath("$SHIP~cap_file");
        if (string.IsNullOrWhiteSpace(capFile))
            return;

        string? directory = Path.GetDirectoryName(capFile);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        File.WriteAllLines(
            capFile,
            ships.Select(ship => $"{ship.Shields} {ship.DefOdds} {ship.OffOdds} {ship.Cost} {ship.MaxHolds} {ship.MaxFighters} {ship.InitHolds} {ship.Tpw} {(ship.Defender ? "1" : "0")} {ship.Name}"));

        string bonusFile = Path.Combine(Path.GetDirectoryName(capFile) ?? string.Empty, "dbonus-ships.cfg");
        File.WriteAllLines(bonusFile, ships.Where(ship => ship.Defender).Select(ship => ship.Name));
    }

    private List<MombotPlanetCatalogEntry> LoadMombotPlanetCatalogEntries()
    {
        string filePath = ResolveMombotCurrentFilePath("$PLANET~planet_file");
        var planets = new List<MombotPlanetCatalogEntry>();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return planets;

        foreach (string line in File.ReadLines(filePath))
        {
            if (TryParseMombotCatalogLine(line, 7, out string[] fields, out string name))
            {
                planets.Add(new MombotPlanetCatalogEntry(
                    name,
                    fields[0],
                    fields[1],
                    fields[2],
                    fields[3],
                    fields[4],
                    fields[5],
                    IsMombotTruthy(fields[6])));
            }
        }

        return planets;
    }

    private void WriteMombotPlanetCatalogEntries(IReadOnlyList<MombotPlanetCatalogEntry> planets)
    {
        string planetFile = ResolveMombotCurrentFilePath("$PLANET~planet_file");
        if (string.IsNullOrWhiteSpace(planetFile))
            return;

        string? directory = Path.GetDirectoryName(planetFile);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        File.WriteAllLines(
            planetFile,
            planets.Select(planet => $"{planet.FuelMin} {planet.FuelMax} {planet.OrgMin} {planet.OrgMax} {planet.EquipMin} {planet.EquipMax} {(planet.Keeper ? "1" : "0")}  {planet.Name}"));
    }

    private MombotHotkeyConfigData LoadMombotHotkeyConfigData()
    {
        string filePath = ResolveMombotCurrentFilePath("$mombot_config_file");
        if (!string.IsNullOrWhiteSpace(filePath) &&
            TryLoadMombotHotkeyConfigFromFile(filePath, out MombotHotkeyConfigData? loaded) &&
            loaded != null)
        {
            return loaded;
        }

        string? directory = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory) &&
            TryLoadLegacyMombotHotkeyConfig(
                Path.Combine(directory, "custom_keys.cfg"),
                Path.Combine(directory, "custom_commands.cfg"),
                out MombotHotkeyConfigData? migrated) &&
            migrated != null)
        {
            if (!string.IsNullOrWhiteSpace(filePath))
                WriteMombotHotkeyConfig(migrated);
            return migrated;
        }

        return BuildDefaultMombotHotkeyConfigData();
    }

    private void WriteMombotHotkeyConfig(MombotHotkeyConfigData config)
    {
        string filePath = ResolveMombotCurrentFilePath("$mombot_config_file");
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        WriteMombotHotkeyConfigFile(filePath, config);
        string? directory = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(directory))
            return;

        foreach (string legacyName in new[] { "hotkeys.cfg", "custom_keys.cfg", "custom_commands.cfg" })
        {
            string legacyPath = Path.Combine(directory, legacyName);
            try
            {
                if (!string.Equals(Path.GetFullPath(legacyPath), Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(legacyPath))
                {
                    File.Delete(legacyPath);
                }
            }
            catch
            {
            }
        }
    }

    private static bool TryParseMombotCatalogLine(string line, int fixedFieldCount, out string[] fields, out string trailingName)
    {
        fields = Array.Empty<string>();
        trailingName = string.Empty;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        string[] tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < fixedFieldCount + 1)
            return false;

        fields = tokens.Take(fixedFieldCount).ToArray();
        trailingName = string.Join(" ", tokens.Skip(fixedFieldCount));
        return !string.IsNullOrWhiteSpace(trailingName);
    }

    private static bool TryGetMombotHotkeySlotFromSelection(char selection, out int slot)
    {
        const string options = "1234567890ABCDEFGHIJKLMNOPRSTUVWX";
        int index = options.IndexOf(selection);
        slot = index + 1;
        return index >= 0;
    }

    private static bool TryGetMombotPagedItemOffset(char selection, out int offset)
    {
        if (selection >= '0' && selection <= '9')
        {
            offset = selection == '0' ? 0 : selection - '0';
            return true;
        }

        offset = -1;
        return false;
    }

    private static string GetMombotHotkeySlotLabel(int slot)
    {
        const string options = "1234567890ABCDEFGHIJKLMNOPRSTUVWX";
        return slot >= 1 && slot <= options.Length ? options[slot - 1].ToString() : slot.ToString();
    }

    private static string GetMombotHotkeySlotTitle(int slot, string command)
    {
        string[] builtIns =
        {
            "Auto Kill",
            "Auto Capture",
            "Auto Refurb",
            "Surround",
            "Holo-Torp",
            "Transwarp Drive",
            "Planet Macros",
            "Quick Script Loading",
            "Dny Holo Kill",
            "Stop Current Mode",
            "Dock Macros",
            "Exit Enter",
            "Mow",
            "Fast Foton",
            "Clear Sector",
            "Preferences",
            "LS Dock Shopper",
        };

        if (slot >= 1 && slot <= builtIns.Length)
            return builtIns[slot - 1];

        return string.IsNullOrWhiteSpace(command) || command == "0"
            ? $"Custom Hotkey {slot - 17}"
            : command;
    }

    private static string GetMombotPreferencesPageTitle(MombotPreferencesPage page)
    {
        return page switch
        {
            MombotPreferencesPage.General => "***Preferences",
            MombotPreferencesPage.GameStats => "***Game Stats",
            MombotPreferencesPage.Hotkeys => "***Hot Keys",
            MombotPreferencesPage.ShipInfo => "***Ship Info",
            MombotPreferencesPage.PlanetTypes => "***Planet Types",
            MombotPreferencesPage.PlanetList => "***Planet List",
            MombotPreferencesPage.TraderList => "***Trader List",
            _ => "***Preferences",
        };
    }

    private int GetMombotPreferencesLayoutWidth()
    {
        int columns = _buffer.Columns > 0 ? _buffer.Columns : 110;
        return Math.Clamp(columns - 2, 78, 110);
    }

    private readonly record struct MombotPreferencesDisplayCell(string Text, int VisibleWidth);

    private static void AppendMombotPreferencesHeader(System.Text.StringBuilder body, string title, string subtitle)
    {
        body.Append("\x1b[1;33mMombot ").Append(title).Append("\x1b[0m");
        if (!string.IsNullOrWhiteSpace(subtitle))
            body.Append(" - ").Append(subtitle);
        body.Append("\r\n\r\n");
    }

    private static MombotPreferencesDisplayCell BuildMombotPreferencesSectionCell(string title, int width)
    {
        int visibleWidth = Math.Max(width, title.Length);
        int pad = Math.Max(0, visibleWidth - title.Length);
        int leftPad = pad / 2;
        int rightPad = pad - leftPad;
        string text = "\x1b[1;36m" + new string(' ', leftPad) + title + new string(' ', rightPad) + "\x1b[0m";
        return new MombotPreferencesDisplayCell(text, visibleWidth);
    }

    private static MombotPreferencesDisplayCell BuildMombotPreferencesKeyValueCell(string key, string label, string value, int labelWidth = 18)
    {
        string safeValue = FormatMombotPreferencesValue(value);
        string paddedLabel = label.PadRight(labelWidth);
        string text = "\x1b[1;35m<\x1b[1;32m" + key + "\x1b[1;35m>\x1b[0m " +
            "\x1b[1;37m" + paddedLabel + "\x1b[0m " +
            "\x1b[1;33m" + safeValue + "\x1b[0m";
        int visibleWidth = 3 + 1 + labelWidth + 1 + safeValue.Length;
        return new MombotPreferencesDisplayCell(text, visibleWidth);
    }

    private static MombotPreferencesDisplayCell BuildMombotPreferencesLocationCell(string key, string label, string shortLabel, string value)
    {
        string safeValue = FormatMombotPreferencesValue(value);
        string paddedLabel = (label + ":").PadRight(12);
        string paddedShortLabel = ("(" + shortLabel + ")").PadRight(4);
        string text = "\x1b[1;35m<\x1b[1;32m" + key + "\x1b[1;35m>\x1b[0m " +
            "\x1b[1;37m" + paddedLabel + "\x1b[0m " +
            "\x1b[1;37m" + paddedShortLabel + "\x1b[0m " +
            "\x1b[1;33m" + safeValue + "\x1b[0m";
        int visibleWidth = 3 + 1 + 12 + 1 + 4 + 1 + safeValue.Length;
        return new MombotPreferencesDisplayCell(text, visibleWidth);
    }

    private static MombotPreferencesDisplayCell BuildMombotPreferencesStatCell(string label, string value, int labelWidth = 18)
    {
        string safeValue = FormatMombotPreferencesValue(value);
        string paddedLabel = label.PadRight(labelWidth);
        string text = "\x1b[1;37m" + paddedLabel + "\x1b[0m " +
            "\x1b[1;33m" + safeValue + "\x1b[0m";
        int visibleWidth = labelWidth + 1 + safeValue.Length;
        return new MombotPreferencesDisplayCell(text, visibleWidth);
    }

    private static MombotPreferencesDisplayCell BuildMombotPreferencesHotkeyCell(string key, string title, string binding, int titleWidth = 24)
    {
        string safeBinding = FormatMombotPreferencesValue(binding);
        string paddedTitle = title.PadRight(titleWidth);
        string text = "\x1b[1;35m<\x1b[1;32m" + key + "\x1b[1;35m>\x1b[0m " +
            "\x1b[1;37m" + paddedTitle + "\x1b[0m " +
            "\x1b[1;33m" + safeBinding + "\x1b[0m";
        int visibleWidth = 3 + 1 + titleWidth + 1 + safeBinding.Length;
        return new MombotPreferencesDisplayCell(text, visibleWidth);
    }

    private static void AppendMombotPreferencesTwoColumnCells(
        System.Text.StringBuilder body,
        IReadOnlyList<MombotPreferencesDisplayCell> leftColumn,
        IReadOnlyList<MombotPreferencesDisplayCell> rightColumn,
        int columnWidth,
        int columnGap)
    {
        int rows = Math.Max(leftColumn.Count, rightColumn.Count);
        for (int i = 0; i < rows; i++)
        {
            MombotPreferencesDisplayCell left = i < leftColumn.Count
                ? leftColumn[i]
                : new MombotPreferencesDisplayCell(string.Empty, 0);
            MombotPreferencesDisplayCell right = i < rightColumn.Count
                ? rightColumn[i]
                : new MombotPreferencesDisplayCell(string.Empty, 0);

            body.Append(left.Text);
            int spacing = Math.Max(columnGap, columnWidth - left.VisibleWidth + columnGap);
            body.Append(' ', spacing);
            body.Append(right.Text);
            body.Append("\r\n");
        }
    }

    private static void AppendMombotPreferencesStyledFooter(System.Text.StringBuilder body, string leftHint, string rightHint, string miscHint = "Any other key exits", int totalWidth = 110)
    {
        string leftText = FormatMombotPreferencesNavHint(leftHint);
        string rightText = FormatMombotPreferencesNavHint(rightHint);
        int visibleWidth = leftHint.Length + rightHint.Length;
        int spacing = Math.Max(6, totalWidth - visibleWidth);

        body.Append(leftText)
            .Append(' ', spacing)
            .Append(rightText)
            .Append("\r\n")
            .Append("\x1b[0;37m")
            .Append(miscHint)
            .Append("\x1b[0m\r\n");
    }

    private static string FormatMombotPreferencesNavHint(string text)
    {
        return text
            .Replace("[<]", "\x1b[1;35m[\x1b[1;32m<\x1b[1;35m]\x1b[0m")
            .Replace("[>]", "\x1b[1;35m[\x1b[1;32m>\x1b[1;35m]\x1b[0m");
    }

    private static string FormatMombotPreferencesValue(string value)
        => string.IsNullOrWhiteSpace(value) ? "(empty)" : value.Trim();

    private static void AppendMombotPreferencesEntry(System.Text.StringBuilder body, string key, string label, string value)
    {
        body.Append('[').Append(key).Append("] ")
            .Append(label.PadRight(24))
            .Append(value)
            .Append("\r\n");
    }

    private static void AppendMombotPreferencesFooter(System.Text.StringBuilder body, string nextHint, string prevHint, string miscHint)
    {
        body.Append("\r\n")
            .Append(nextHint)
            .Append("   ")
            .Append(prevHint)
            .Append("\r\n")
            .Append(miscHint)
            .Append("\r\n");
    }

    private static string MaskMombotSecret(string value)
        => string.IsNullOrWhiteSpace(value) ? "(empty)" : new string('*', Math.Max(4, value.Trim().Length));

    private static string FormatMombotBoolDisplay(string value)
        => IsMombotTruthy(value) ? "Yes" : "No";

    private static string FormatMombotDefinedSectorDisplay(string value)
        => int.TryParse(value, out int sector) && sector > 0 ? sector.ToString() : "Not Defined";

    private static string FormatMombotHotkeyDisplay(string value)
    {
        if (string.IsNullOrEmpty(value) || value == "0")
            return "Undefined";

        return value[0] switch
        {
            '\t' => "TAB-TAB",
            '\r' => "TAB-Enter",
            '\b' => "TAB-Backspace",
            ' ' => "TAB-Spacebar",
            _ => "TAB-" + value,
        };
    }

    private static bool IsMombotTruthy(string value)
    {
        string normalized = (value ?? string.Empty).Trim();
        return string.Equals(normalized, "1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static void PersistMombotVars(string value, params string[] names)
    {
        foreach (string name in names.Where(static name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Core.ScriptRef.SetCurrentGameVar(name, value);
            Core.ScriptRef.OnVariableSaved?.Invoke(name, value);
        }
    }

    private static void PersistMombotBoolean(bool enabled, params string[] names)
        => PersistMombotVars(enabled ? "1" : "0", names);

    private static bool CanBindMombotHotkeyCode(IReadOnlyList<string> hotkeys, int charCode, string slotValue)
    {
        if (charCode <= 0 || charCode > hotkeys.Count)
            return false;

        string existing = hotkeys[charCode - 1];
        return string.IsNullOrWhiteSpace(existing) || existing == "0" || existing == slotValue;
    }

    private static void SetMombotHotkeyCode(IList<string> hotkeys, int charCode, string slotValue)
    {
        if (charCode >= 1 && charCode <= hotkeys.Count)
            hotkeys[charCode - 1] = slotValue;
    }

    private static void ClearMombotHotkeyCode(IList<string> hotkeys, int charCode, string slotValue)
    {
        if (charCode >= 1 && charCode <= hotkeys.Count && hotkeys[charCode - 1] == slotValue)
            hotkeys[charCode - 1] = "0";
    }

    private static bool IsMombotBubbleSector(Core.SectorData sector)
        => sector.Variables.TryGetValue("BUBBLE", out string? value) && IsMombotTruthy(value);

    private string BuildMombotMacroHelpLine()
    {
        if (_mombotMacroContext is not { } context)
            return "mombot grid: H=holo D=density S=surround X=xenter Esc=cancel";

        string line = "mombot grid: H=holo D=density S=surround X=xenter";
        if (context.AdjacentSectors.Count > 0)
        {
            string sectorKeys = string.Join(" ", context.AdjacentSectors
                .Take(10)
                .Select((sector, index) => $"{((index + 1) % 10)}={sector}"));
            line += " " + sectorKeys;
        }

        return line + " Esc=cancel";
    }

    private bool TryHandleMombotMacroKey(byte value)
    {
        if (_mombotMacroContext is not { } context)
        {
            EndMombotMacroPrompt();
            return true;
        }

        if (value >= (byte)'0' && value <= (byte)'9')
        {
            int index = value == (byte)'0' ? 9 : value - (byte)'1';
            if (index >= 0 && index < context.AdjacentSectors.Count)
            {
                int sector = context.AdjacentSectors[index];
                _ = ExecuteMombotMacroActionAsync(async macroContext =>
                {
                    if (macroContext.Surface == MombotPromptSurface.Citadel)
                        await ExecuteMombotUiCommandAsync($"pgrid {sector} scan");
                    else
                        await SendMombotServerMacroAsync(BuildMombotMoveMacro(sector));
                });
                return true;
            }
        }

        switch (char.ToUpperInvariant((char)value))
        {
            case 'H':
                _ = ExecuteMombotMacroActionAsync(macroContext =>
                    SendMombotServerMacroAsync(BuildMombotScanMacro(holo: true, macroContext)));
                return true;

            case 'D':
                _ = ExecuteMombotMacroActionAsync(macroContext =>
                    SendMombotServerMacroAsync(BuildMombotScanMacro(holo: false, macroContext)));
                return true;

            case 'S':
                _ = ExecuteMombotMacroActionAsync(_ => ExecuteMombotUiCommandAsync("surround"));
                return true;

            case 'X':
                _ = ExecuteMombotMacroActionAsync(_ => ExecuteMombotUiCommandAsync("xenter"));
                return true;
        }

        return false;
    }

    private async Task ExecuteMombotMacroActionAsync(Func<MombotGridContext, Task> action)
    {
        MombotGridContext? context = _mombotMacroContext;
        if (context == null)
        {
            _mombotMacroPromptOpen = false;
            _mombotMacroContext = null;
            RedrawMombotPrompt();
            return;
        }

        await action(context);
        if (!_mombotPromptOpen)
            return;

        if (_gameInstance == null || !_gameInstance.IsConnected)
        {
            _mombotMacroPromptOpen = false;
            _mombotMacroContext = null;
            RedrawMombotPrompt();
            return;
        }

        MombotGridContext refreshedContext = BuildMombotGridContext();
        if (refreshedContext.Surface != MombotPromptSurface.Command &&
            refreshedContext.Surface != MombotPromptSurface.Citadel)
        {
            _mombotMacroPromptOpen = false;
            _mombotMacroContext = null;
            RedrawMombotPrompt();
            return;
        }

        _mombotMacroPromptOpen = true;
        _mombotMacroContext = refreshedContext;
    }

    private void PublishMombotLocalMessage(string message)
    {
        if (_gameInstance != null)
            _gameInstance.ClientMessage("\r\n" + message + "\r\n");
        else
            _parser.Feed("\r\n" + message + "\r\n");

        if (_mombotPromptOpen || _mombotHotkeyPromptOpen || _mombotScriptPromptOpen || _mombotPreferencesOpen)
            RedrawMombotPrompt();
        else
            FocusActiveTerminal();

        _buffer.Dirty = true;
    }

    private bool TryInterceptMombotCommandPrompt(byte[] bytes)
    {
        if (_gameInstance == null ||
            !_mombot.Enabled ||
            _mombotPromptOpen ||
            _mombotHotkeyPromptOpen ||
            _mombotScriptPromptOpen ||
            _gameInstance.IsProxyMenuActive)
        {
            return false;
        }

        if (bytes.Length != 1 || bytes[0] != (byte)'>')
            return false;

        Core.ModInterpreter? interpreter = CurrentInterpreter;
        if (interpreter == null ||
            interpreter.HasKeypressInputWaiting ||
            interpreter.IsAnyScriptWaitingForInput())
        {
            return false;
        }

        MombotPromptSurface surface = GetMombotPromptSurface();
        if (_gameInstance.IsConnected && surface == MombotPromptSurface.Unknown)
            return false;

        BeginMombotPrompt();
        return true;
    }

    private bool TryInterceptMombotHotkeyAccess(byte[] bytes)
    {
        if (_gameInstance == null ||
            !_mombot.Enabled ||
            _mombotHotkeyPromptOpen ||
            _mombotScriptPromptOpen ||
            _gameInstance.IsProxyMenuActive)
        {
            return false;
        }

        if (bytes.Length != 1 || bytes[0] != 0x09)
            return false;

        Core.ModInterpreter? interpreter = CurrentInterpreter;
        if (interpreter == null ||
            interpreter.HasKeypressInputWaiting ||
            interpreter.IsAnyScriptWaitingForInput())
        {
            return false;
        }

        BeginMombotHotkeyPrompt();
        return true;
    }

}
