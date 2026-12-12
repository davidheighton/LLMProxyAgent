using System.Runtime.CompilerServices;
using System.Text;

[assembly: InternalsVisibleTo("LLMSurvivingProxyAgent.TradeWars.Tests")]

namespace LLMSurvivingProxyAgent.Runtime;

internal sealed class TradeWarsLoginPromptSequence(
    string gameLetter,
    bool allowAuthenticatedCommandPrompt = false)
{
    // Game X replays the message log at login, one [Pause] per screen, ending with "[Pause] - Delete messages?
    // (Y/N) [N]" (Enter keeps them). A long fight left ~40 messages and six pauses locked an Enterprise out of the game.
    // A corp offline for a day replays every deployed-fighter report: on 2026-12-04 ~33 game hours took ~1,400 pauses
    // at about 11 a second, and a cap of 80 stopped all five members on every retry (each fresh login replays from the
    // start). The cap only guards against a runaway loop, so it allows several minutes of replay.
    private const int MaximumPauseResponses = 5000;
    private int _pauseResponses;
    private string? _loginName;
    private string? _traderAlias;
    private string? _shipName;
    private string? _homePlanetName;
    private string? _password;
    private bool _loginNameSent;
    private bool _gameLetterSent;
    private bool _menuChoiceSent;
    private int _menuChoices;
    private const int MaximumMenuChoices = 2;
    private bool _newCharacterOffered;
    private bool _passwordSent;
    private bool _passwordConfirmationSent;
    private bool _traderAliasSent;
    private bool _traderAliasChoiceSent;
    private int _aliasRetries;
    private const int MaximumAliasRetries = 2;
    private bool _traderAliasPreviewAccepted;
    private bool _shipNameSent;
    private bool _shipNameConfirmed;
    private bool _homePlanetNameSent;
    private bool _homePlanetNameConfirmed;
    private int _planetExitsSent;
    private const int MaximumPlanetExits = 2;

    public bool PasswordSubmitted => _passwordSent;

    private bool _dailyLogMayBeWaiting;

    /// <summary>A retry after a blocked login can find the server already at the daily log: Enter moves past it.</summary>
    public void ExpectDailyLog() => _dailyLogMayBeWaiting = true;

    // Home-planet naming and its confirmation are optional on some games; the confirmed ship name is the last
    // step every new character completes.
    private bool NewCharacterSetupComplete => !_newCharacterOffered || _shipNameConfirmed;
    public bool ShouldStopAfterProgress => _menuChoiceSent || _newCharacterOffered || _passwordSent;

    public void SetLoginName(string loginName) => _loginName = loginName;

    /// <summary>Re-entering the game from the TWGS menu: the BBS name was already accepted on this connection.</summary>
    public void MarkLoginNameAccepted() => _loginNameSent = true;

    /// <summary>Back at the game's own menu (a destroyed ship ends there): the game is already selected.</summary>
    public void MarkGameSelected()
    {
        _loginNameSent = true;
        _gameLetterSent = true;
    }

    public void SetTraderAlias(string traderAlias) => _traderAlias = traderAlias;

    public void SetExistingGamePassword(string password) => _password = password;

    public void SetNewCharacterCredentials(
        string traderAlias,
        string password,
        string shipName,
        string homePlanetName)
    {
        _traderAlias = traderAlias;
        _password = password;
        _shipName = shipName;
        _homePlanetName = homePlanetName;
    }

    public async Task<LoginPromptResult> HandlePromptAsync(
        string surface,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> sendAsync,
        CancellationToken cancellationToken)
    {
        switch (surface)
        {
            case "BBSName" when !_loginNameSent:
                await SendRequiredValueAsync(_loginName, "login name", sendAsync, cancellationToken)
                    .ConfigureAwait(false);
                _loginNameSent = true;
                return LoginPromptResult.InputSent;
            // The server echoes the typed name on the same prompt line; that echo is not a new prompt.
            case "BBSName" when _loginNameSent && !_gameLetterSent:
                return LoginPromptResult.Ignored;
            case "ServerRegistration" when _loginNameSent && !_gameLetterSent:
                await sendAsync(Encoding.ASCII.GetBytes(gameLetter), cancellationToken).ConfigureAwait(false);
                _gameLetterSent = true;
                return LoginPromptResult.InputSent;
            case "ServerRegistration" when _gameLetterSent:
                return LoginPromptResult.Ignored;
            // Newer TWGS servers end the banner with the game-selection menu; it is also where an idle player lands.
            case "GameSelection" when _loginNameSent && !_gameLetterSent:
                await sendAsync(Encoding.ASCII.GetBytes(gameLetter), cancellationToken).ConfigureAwait(false);
                _gameLetterSent = true;
                return LoginPromptResult.InputSent;
            case "GameSelection" when _gameLetterSent:
                return LoginPromptResult.Ignored;
            // A stray quit question is never part of a login: decline it, or both the login and the in-game watchdog
            // wait on each other (observed 2026-11-27: a capture pilot sat at "Confirmed? (Y/N)?" for minutes).
            case "QuitConfirmation":
                await SendAsync("N", sendAsync, cancellationToken).ConfigureAwait(false);
                return LoginPromptResult.InputSent;
            case "Pause" when _pauseResponses < MaximumPauseResponses:
                _pauseResponses++;
                await SendAsync("*", sendAsync, cancellationToken).ConfigureAwait(false);
                return LoginPromptResult.InputSent;
            // The game's own menu as the first prompt met (a reconnect after a drop lands there: observed 2026-12-06
            // 23:53, 05's three logins all ended "unexpected or repeated 'Menu' prompt" and its episode stayed in
            // Error): the BBS name and the game are already accepted, so choose from it.
            case "Menu" when !_loginNameSent && _menuChoices < MaximumMenuChoices:
                MarkGameSelected();
                _menuChoiceSent = true;
                _menuChoices++;
                await SendAsync("T*", sendAsync, cancellationToken).ConfigureAwait(false);
                return LoginPromptResult.InputSent;
            case "Menu" when _gameLetterSent && _menuChoices < MaximumMenuChoices:
                // A redrawn menu means the server dropped the choice (observed 2026-11-26: "unexpected or repeated
                // 'Menu' prompt" stopped two members' logins at once); choose again before giving up.
                _menuChoiceSent = true;
                _menuChoices++;
                await SendAsync("T*", sendAsync, cancellationToken).ConfigureAwait(false);
                return LoginPromptResult.InputSent;
            case "DailyLog" when _menuChoiceSent || _dailyLogMayBeWaiting:
                await SendAsync("*", sendAsync, cancellationToken).ConfigureAwait(false);
                return LoginPromptResult.InputSent;
            case "ClearAvoids":
                await sendAsync(Encoding.ASCII.GetBytes("N"), cancellationToken).ConfigureAwait(false);
                return LoginPromptResult.InputSent;
            case "NewCharacter" when _menuChoiceSent && !_newCharacterOffered:
                await sendAsync(Encoding.ASCII.GetBytes("Y"), cancellationToken).ConfigureAwait(false);
                _newCharacterOffered = true;
                return LoginPromptResult.InputSent;
            case "Password" when _newCharacterOffered && !_passwordSent:
                await SendRequiredValueAsync(_password, "new game password", sendAsync, cancellationToken)
                    .ConfigureAwait(false);
                _passwordSent = true;
                return LoginPromptResult.InputSent;
            case "Password" when _newCharacterOffered && !_passwordConfirmationSent:
                await SendRequiredValueAsync(_password, "new game password", sendAsync, cancellationToken)
                    .ConfigureAwait(false);
                _passwordConfirmationSent = true;
                return LoginPromptResult.InputSent;
            case "Password" when !_passwordSent:
                await SendRequiredValueAsync(_password, "existing game password", sendAsync, cancellationToken)
                    .ConfigureAwait(false);
                _passwordSent = true;
                return LoginPromptResult.InputSent;
            case "PasswordConfirmation" when _newCharacterOffered && _passwordSent &&
                                                !_passwordConfirmationSent:
                await SendRequiredValueAsync(_password, "new game password", sendAsync, cancellationToken)
                    .ConfigureAwait(false);
                _passwordConfirmationSent = true;
                return LoginPromptResult.InputSent;
            case "Password" when _newCharacterOffered && _passwordConfirmationSent:
                return LoginPromptResult.Ignored;
            // The alias is answered at the server's own prompts; typing it after the introductory line was
            // sometimes discarded when the server flushed input before asking for the alias.
            case "TraderAlias" when _newCharacterOffered:
                return LoginPromptResult.Ignored;
            case "TraderAliasChoice" when _newCharacterOffered && !_traderAliasChoiceSent && !_traderAliasSent:
                await sendAsync(Encoding.ASCII.GetBytes("N"), cancellationToken).ConfigureAwait(false);
                _traderAliasChoiceSent = true;
                return LoginPromptResult.InputSent;
            case "TraderAliasChoice" when _newCharacterOffered:
                return LoginPromptResult.Ignored;
            case "TraderAliasName" when _newCharacterOffered && !_traderAliasSent:
                await SendRequiredValueAsync(_traderAlias, "trader alias", sendAsync, cancellationToken)
                    .ConfigureAwait(false);
                _traderAliasSent = true;
                return LoginPromptResult.InputSent;
            // A repeated alias prompt means the server rejected the alias (for example, it contained the BBS name).
            case "TraderAliasName" when _newCharacterOffered && !_traderAliasPreviewAccepted &&
                                        _aliasRetries < MaximumAliasRetries:
                _aliasRetries++;
                _traderAlias = AutonomousTestWorker.DeriveDistinctTraderAlias(_loginName ?? string.Empty);
                await SendRequiredValueAsync(_traderAlias, "trader alias", sendAsync, cancellationToken)
                    .ConfigureAwait(false);
                return LoginPromptResult.InputSent;
            case "TraderAliasName" when _newCharacterOffered && !_traderAliasPreviewAccepted:
                throw new InvalidDataException("The server rejected every generated trader alias.");
            case "TraderAliasName" when _newCharacterOffered:
                return LoginPromptResult.Ignored;
            case "TraderAliasPreview" when _newCharacterOffered && _traderAliasSent &&
                                               !_traderAliasPreviewAccepted:
                return LoginPromptResult.Ignored;
            case "TraderAliasPreview" when _traderAliasPreviewAccepted:
                return LoginPromptResult.Ignored;
            case "NameConfirmation" when _newCharacterOffered && _traderAliasSent &&
                                           !_traderAliasPreviewAccepted:
                await SendAsync("Y", sendAsync, cancellationToken).ConfigureAwait(false);
                _traderAliasPreviewAccepted = true;
                return LoginPromptResult.InputSent;
            case "ShipName" when _newCharacterOffered && _traderAliasPreviewAccepted &&
                                 !_shipNameSent:
                await SendRequiredValueAsync(_shipName, "ship name", sendAsync, cancellationToken)
                    .ConfigureAwait(false);
                _shipNameSent = true;
                return LoginPromptResult.InputSent;
            case "NameConfirmation" when _newCharacterOffered && _shipNameSent &&
                                           !_shipNameConfirmed:
                await SendAsync("Y", sendAsync, cancellationToken).ConfigureAwait(false);
                _shipNameConfirmed = true;
                return LoginPromptResult.InputSent;
            case "HomePlanetName" when _newCharacterOffered && _shipNameConfirmed &&
                                       !_homePlanetNameSent:
                await SendRequiredValueAsync(
                    _homePlanetName,
                    "home planet name",
                    sendAsync,
                    cancellationToken).ConfigureAwait(false);
                _homePlanetNameSent = true;
                return LoginPromptResult.InputSent;
            case "NameConfirmation" when _newCharacterOffered && _homePlanetNameSent &&
                                           !_homePlanetNameConfirmed:
                await SendAsync("Y", sendAsync, cancellationToken).ConfigureAwait(false);
                _homePlanetNameConfirmed = true;
                return LoginPromptResult.InputSent;
            // After a death the game issues a new ship at login and asks to christen it ("You must now christen your
            // new Kvertoo Sydney Shuttle ... What do you want to name your ship?"), even for an existing character.
            case "ShipName" when !_newCharacterOffered && !_shipNameSent:
                await SendAsync((_shipName is { Length: > 0 } ? _shipName : "Galileo") + "*", sendAsync, cancellationToken)
                    .ConfigureAwait(false);
                _shipNameSent = true;
                return LoginPromptResult.InputSent;
            case "NameConfirmation" when !_newCharacterOffered && _shipNameSent && !_shipNameConfirmed:
                await SendAsync("Y", sendAsync, cancellationToken).ConfigureAwait(false);
                _shipNameConfirmed = true;
                return LoginPromptResult.InputSent;
            // New characters (and characters that logged off while landed) start at the planet prompt.
            case "Planet" when _passwordSent && NewCharacterSetupComplete &&
                               _planetExitsSent < MaximumPlanetExits:
                _planetExitsSent++;
                await SendAsync("Q", sendAsync, cancellationToken).ConfigureAwait(false);
                return LoginPromptResult.InputSent;
            case "PortTradeQuantity" when allowAuthenticatedCommandPrompt:
            case "Command" when allowAuthenticatedCommandPrompt &&
                                NewCharacterSetupComplete:
            case "Command" when _passwordSent && NewCharacterSetupComplete:
            case "MoveSector" when allowAuthenticatedCommandPrompt:
            case "StopInSector" when allowAuthenticatedCommandPrompt:
            case "AutopilotConfirmation" when allowAuthenticatedCommandPrompt:
            // A ship that logged off mid-fight (or idle-kicked during one) re-enters straight into the encounter;
            // these prompts only appear inside the game, so the login is complete and the worker answers them.
            case "CombatAction" when allowAuthenticatedCommandPrompt:
            case "FighterEncounter" when allowAuthenticatedCommandPrompt:
            case "WarpConfirmation" when allowAuthenticatedCommandPrompt:
                return LoginPromptResult.Authenticated;
            case "UnsupportedAccountSetup":
                throw new InvalidDataException(
                    "The server requested an unsupported account setup flow.");
            case "Pause" when _pauseResponses >= MaximumPauseResponses:
                throw new InvalidDataException("The login flow exceeded its allowed pause count.");
            case "BBSName" or "Menu" or "NewCharacter" or "Password" or "TraderAliasPreview" or
                "PasswordConfirmation" or "TraderAlias" or "ShipName" or "HomePlanetName" or
                "NameConfirmation" or "Command":
                throw new InvalidDataException(
                    $"The login flow received an unexpected or repeated '{surface}' prompt.");
            default:
                return LoginPromptResult.Ignored;
        }
    }

    private static Task SendRequiredValueAsync(
        string? value,
        string valueName,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> sendAsync,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException($"No {valueName} is available for the observed prompt.");
        }

        return SendAsync(value + "*", sendAsync, cancellationToken);
    }

    private static Task SendAsync(
        string input,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> sendAsync,
        CancellationToken cancellationToken) =>
        sendAsync(Encoding.ASCII.GetBytes(input.Replace('*', '\r')), cancellationToken);
}

internal enum LoginPromptResult
{
    Ignored,
    InputSent,
    Authenticated
}
