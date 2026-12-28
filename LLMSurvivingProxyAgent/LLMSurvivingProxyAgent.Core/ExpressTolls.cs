using System.Globalization;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// Pays small tolls on an express move and flies on. Express took corp-d's colonizer 12 hops to Terra in 4 seconds against 40 on foot, but on the
/// way back one toll fighter of 5 credits ended it and the ship walked for 20 minutes (2026-12-27 18:18). The TWX warp scripts answer P, Y, and
/// then N to "Stop in this sector?", after which the autopilot goes on.
/// </summary>
/// <remarks>Fighter reports print a waiting question again and again, so each question gets one key: a second would fall on the next one.</remarks>
public sealed partial class ExpressTolls
{
    /// <summary>The most paid at one sector, and the most tolls on one move.</summary>
    public const long HighestToll = 500;
    public const int MostTolls = 12;

    [GeneratedRegex(@"^\s*Option\?\s*\((?<keys>[A-Z?,]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex Encounter();

    [GeneratedRegex(@"let you pass for a toll of (?<price>[\d,]+) credit", RegexOptions.IgnoreCase)]
    private static partial Regex Price();

    [GeneratedRegex(@"^\s*Sector\s*:\s*\d+")]
    private static partial Regex SectorShown();

    private char _lastKey;
    private int _sectorsAtLastStop;
    private bool _refused;

    public int Paid { get; private set; }

    /// <summary>Whether the fighters' question is one this move does not answer: no toll is offered, it was too high, or there were too many.</summary>
    public bool GivesUp(string prompt) =>
        Encounter().Match(prompt) is { Success: true } options &&
        (_refused || Paid >= MostTolls || !options.Groups["keys"].Value.Split(',').Contains("P", StringComparer.OrdinalIgnoreCase));

    /// <summary>The key for one of the three questions, or null when it has had its answer.</summary>
    /// <param name="lines">What the game printed since the move began, oldest first.</param>
    public string? Answer(string prompt, IEnumerable<string> lines)
    {
        if (Encounter().IsMatch(prompt))
        {
            return Once('P');
        }
        if (prompt.Contains("Do you want to pay it", StringComparison.OrdinalIgnoreCase))
        {
            if (_lastKey != 'P')
            {
                return null;
            }
            string? price = lines.Select(line => Price().Match(line)).LastOrDefault(match => match.Success)?.Groups["price"].Value;
            bool pays = long.TryParse(price?.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out long toll) &&
                        toll <= HighestToll;
            _refused = !pays;
            Paid += pays ? 1 : 0;
            _lastKey = 'Y';
            return pays ? "Y" : "N";
        }
        if (KeyTiming.AsksToStopHere(prompt))
        {
            int sectors = lines.Count(line => SectorShown().IsMatch(line));
            if (_lastKey == 'N' && sectors == _sectorsAtLastStop)
            {
                return null;
            }
            _sectorsAtLastStop = sectors;
            _lastKey = 'N';
            return "N";
        }
        return null;
    }

    private string? Once(char key)
    {
        if (_lastKey == key)
        {
            return null;
        }
        _lastKey = key;
        return key.ToString();
    }
}
