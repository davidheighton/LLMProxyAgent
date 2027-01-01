using System.Net;
using System.Net.Sockets;
using System.Text;
using LLMSurvivingProxyAgent.Core;
using TWXProxy.Core;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>The sell-steal-move script in the real script engine, against two ports that answer as Game X's did on 2026-12-28.</summary>
// A client registers itself for the whole process, so nothing else may run beside it.
[Collection(nameof(DeadLinkTests))]
public sealed class SellStealMoveScriptTests
{
    [Theory]
    [InlineData(5, 0, false, 5, null, "done", 5)]
    [InlineData(9, 4, false, 3, 200, "busted", 4)] // the fourth steal is caught, at the second port
    [InlineData(9, 0, true, 1, null, "guarded", 1)] // somebody's fighters hold the second port
    [InlineData(5, 0, false, 5, null, "done", 5, false, 1)] // one toll fighter at each port: attacked every time
    [InlineData(5, 0, false, 5, null, "done", 5, false, 1, true)] // the same under a truce: paid
    [InlineData(9, 0, false, 1, null, "guarded", 1, false, 5_000)] // a toll that is a guard: back out, past the other port's toll
    [InlineData(5, 0, false, 5, null, "done", 5, true)] // the message switch left its line where the prompt was
    [InlineData(9, 4, false, 3, 200, "busted", 4, false, 1)] // busted with the way to the next port typed ahead, and a toll fighter on it
    [InlineData(9, 0, false, 9, null, "done", 9, false, 0, false, true)] // SST: a ship at each port, no move
    [InlineData(9, 5, false, 4, 100, "busted", 5, false, 0, false, true)]
    [InlineData(6, 0, false, 3, null, "short", 4, false, 0, false, false, 4)] // the dock is one hold short: no second steal at the other port
    [InlineData(6, 0, false, 3, null, "short", 4, false, 1, false, false, 4)]
    [InlineData(4, 0, false, 0, null, "short", 1, false, 0, false, false, 1)] // short on the first steal: the other port may be the last run's
    [InlineData(5, 0, false, 5, null, "done", 5, false, 0, false, false, 0, 0, true)] // two warps apart: through the sector between
    [InlineData(9, 4, false, 3, 200, "busted", 4, false, 1, false, false, 0, 0, true)] // the same with a toll on the way and a bust
    [InlineData(9, 0, false, 1, null, "avoided", 1, false, 0, false, false, 0, 0, false, true)] // a sector marked to be avoided: stay out
    [InlineData(5, 0, false, 5, null, "done", 5, false, 0, false, false, 0, 8)] // eight Fuel Ore aboard, and more on the dock than fits
    public async Task TheScriptSellsStealsAndMoves(int steals, int bustOn, bool guarded, int stolen, int? bustedAt, string end, int sales, bool promptGone = false, int toll = 0, bool truce = false, bool sst = false, int shortOn = 0, int fuel = 0, bool apart = false, bool avoided = false)
    {
        string results = Path.Combine(Path.GetTempPath(), $"ssm-test-{Guid.NewGuid():N}.txt");
        string script = Path.ChangeExtension(results, ".ts");
        await File.WriteAllTextAsync(script, SellStealMoveScript.Build(100, 200, 50, steals, results, truce ? ",2," : ",3,",
            sst ? 7 : 0, sst ? 12 : 0, apart ? 150 : 0, apart ? 160 : 0));
        string folder = Directory.GetCurrentDirectory();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var interpreter = new ModInterpreter { ProgramDir = Path.GetTempPath() };
        var game = new GameInstance("ssm-test", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, 0, interpreter: interpreter) { AutoReconnect = false };
        ScriptRef.SetActiveGameInstance(game);
        var line = new StringBuilder();
        game.ServerDataReceived += (_, e) => Feed(interpreter, line, e.Text);
        Task<TcpClient> accepting = listener.AcceptTcpClientAsync();
        await game.StartAsync();
        await game.ConnectToServerAsync();
        using TcpClient server = await accepting;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ports = new TwoPorts(bustOn, guarded, toll, truce, shortOn, fuel, avoided);
        Task serving = ports.ServeAsync(server.GetStream(), stop.Token);
        try
        {
            while (!line.ToString().Contains("Command [TL=", StringComparison.Ordinal))
            {
                await Task.Delay(20, stop.Token);
            }
            if (promptGone)
            {
                ScriptRef.SetCurrentLine("Silencing all messages.");
            }
            interpreter.Load(script, true);
            while (!(File.Exists(results) && (await ReadAsync(results)).Any(text => text.StartsWith("end ", StringComparison.Ordinal))))
            {
                await Task.Delay(20, stop.Token);
            }

            SellStealMoveResult result = SellStealMoveScript.Read(await ReadAsync(results));

            Assert.True((stolen, bustedAt, end) == (result.Steals, result.BustedAt, result.End), $"{result}\n{ports.Talk}");
            Assert.Equal((stolen * (50 - fuel), sales * 11_384L), (result.Holds, result.Earned));
            Assert.Empty(ports.Astray); // nothing typed at a prompt that did not ask for it
            Assert.False(ports.StoleTwiceInARow);
            Assert.False(sst && ports.Moves > 0);
            Assert.Equal(apart, ports.Sectors.Contains(150) && ports.Sectors.Contains(160));
        }
        finally
        {
            ScriptRef.SetActiveGameInstance(null);
            stop.Cancel();
            await game.StopAsync();
            await serving;
            Directory.SetCurrentDirectory(folder);
            File.Delete(results);
            File.Delete(script);
        }
    }

    /// <summary>Why the agent gives the engine a full path: a relative one is found once only.</summary>
    [Fact]
    public void OnlyAFullPathIsFoundASecondTime()
    {
        string folder = Directory.GetCurrentDirectory();
        string root = Path.Combine(Path.GetTempPath(), $"ssm-root-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "trading-cashing", "include")); // as in LLMProxyScripts; the engine takes such a folder for its root
        string script = Path.Combine(root, "trading-cashing", SellStealMoveScript.FileName("x"));
        File.WriteAllText(script, "setTextTrigger never :never \"nothing says this\"\r\npause\r\n:never\r\nhalt\r\n");
        try
        {
            bool Runs(ModInterpreter engine, string reference)
            {
                try
                {
                    engine.Load(reference, true);
                    return engine.Count == 1;
                }
                catch (Exception)
                {
                    return false;
                }
            }

            var engine = new ModInterpreter { ProgramDir = Path.GetTempPath(), ScriptDirectory = root };
            Assert.True(Runs(engine, "trading-cashing/" + SellStealMoveScript.FileName("x")));
            Assert.True(Runs(engine, script));
            Assert.False(Runs(engine, "trading-cashing/" + SellStealMoveScript.FileName("x")));
        }
        finally
        {
            Directory.SetCurrentDirectory(folder);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void AStoppedRunStillTellsWhatItStole()
    {
        SellStealMoveResult result = SellStealMoveScript.Read(["credits 1000", "credits 9000", "steal 100 50", "steal 200 48"]);
        Assert.Equal((2, 98, 200, null, "stopped"), (result.Steals, result.Holds, result.LastStealSector, result.BustedAt, result.End));
        Assert.Equal(8_000, result.Earned);
        Assert.Throws<ArgumentOutOfRangeException>(() => SellStealMoveScript.Build(7, 200, 50, 5, "x")); // FedSpace
    }

    /// <summary>Reads while the script still writes: a plain read would lock its next line out.</summary>
    private static async Task<string[]> ReadAsync(string path)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        return (await reader.ReadToEndAsync()).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>As ConnectionLifecycle feeds a script: whole lines to both kinds of trigger, a prompt to text triggers only.</summary>
    private static void Feed(ModInterpreter interpreter, StringBuilder buffer, string text)
    {
        buffer.Append(text.Replace("\n", string.Empty, StringComparison.Ordinal));
        string all = buffer.ToString();
        int from = 0;
        for (int end; (end = all.IndexOf('\r', from)) >= 0; from = end + 1)
        {
            string whole = all[from..end];
            ScriptRef.SetCurrentLine(whole);
            interpreter.TextLineEvent(whole, false);
            ScriptRef.SetCurrentLine(whole);
            interpreter.TextEvent(whole, false);
            interpreter.ActivateTriggers();
        }
        buffer.Clear().Append(all[from..]);
        if (from < all.Length)
        {
            ScriptRef.SetCurrentLine(all[from..]);
            interpreter.AutoTextEvent(all[from..], false);
            interpreter.TextEvent(all[from..], false);
        }
    }

    private sealed class TwoPorts(int bustOn, bool guarded, int toll, bool truce, int shortOn, int fuel, bool avoided)
    {
        private readonly Dictionary<int, int> _dock = new() { [100] = fuel * 50, [200] = fuel * 50 };
        private readonly int _free = 50 - fuel;
        private int _sector = 100;
        private readonly Dictionary<int, int> _parked = new() { [7] = 50, [12] = 50 }; // both ships bring a load
        private int _ship = 7;
        private int _aboard = 50 - fuel;
        private int _steals;
        private int _tries;
        private long _credits = 264_949;
        private int _lastSteal;
        private NetworkStream _stream = null!;
        private CancellationToken _stop;
        private readonly Queue<char> _typed = new();

        public StringBuilder Talk { get; } = new();
        public List<string> Astray { get; } = [];
        public bool StoleTwiceInARow { get; private set; }
        public int Moves { get; private set; }
        public List<int> Sectors { get; } = [];

        public async Task ServeAsync(NetworkStream stream, CancellationToken stop)
        {
            _stream = stream;
            _stop = stop;
            try
            {
                while (true)
                {
                    await SayAsync($"\r\nCommand [TL=00:00:00]:[{_sector}] (?=Help)? : ");
                    char key = char.ToUpperInvariant(await KeyAsync());
                    if (key == '\r')
                    {
                        continue; // a bare Enter draws the prompt again
                    }
                    if (key is not ('P' or 'M' or 'X'))
                    {
                        Astray.Add($"'{key}' at Command");
                        continue;
                    }
                    await SayAsync(key + "\r\n");
                    if (key == 'X')
                    {
                        await BeamAsync();
                        continue;
                    }
                    if (key == 'M')
                    {
                        Moves++;
                        await MoveAsync();
                        continue;
                    }
                    await SayAsync("<A> Attack this Port\r\n<R> Rob this Port\r\n<T> Trade at this Port\r\n\r\nEnter your choice [T] ? ");
                    switch (char.ToUpperInvariant(await KeyAsync()))
                    {
                        case 'T': await TradeAsync(); break;
                        case 'R': await StealAsync(); break;
                        case var other: Astray.Add($"'{other}' at the port"); break;
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // The test is over.
            }
        }

        private async Task TradeAsync()
        {
            await SayAsync($"T\r\n<Port>\r\n\r\nDocking...\r\n\r\nCommerce report for Canis IV: 08:23:50 AM Mon Dec 28, 2054\r\n\r\n" +
                           $"Fuel Ore   Buying    1560    100%       0\r\nOrganics   Selling     34      1%       0\r\nEquipment  Buying    2660    100%     {_aboard}\r\n\r\n" +
                           $"You have {_credits:N0} credits and {_free - _aboard} empty cargo holds.\r\n\r\n");
            if (_aboard > 0)
            {
                await SayAsync($"How many holds of Equipment do you want to sell [{_aboard}]? ");
                await AnswerAsync(string.Empty, "how many to sell");
                await SayAsync($"Agreed, {_aboard} units.\r\n\r\nWe'll buy them for 11,384 credits.\r\nYour offer [11,384] ? ");
                await AnswerAsync(string.Empty, "offer");
                _dock[_sector] += _aboard;
                _aboard = 0;
                _credits += 11_384;
                await SayAsync($"You are a rogue!  We'll take them anyway.\r\n\r\nYou have {_credits:N0} credits and {_free} empty cargo holds.\r\n\r\n");
            }
            await SayAsync("We are selling up to 34.  You have 0 in your holds.\r\nHow many holds of Organics do you want to buy [34]? ");
            await AnswerAsync("0", "how many to buy");
            await SayAsync($"\r\nYou have {_credits:N0} credits and {_free} empty cargo holds.\r\n");
        }

        private async Task StealAsync()
        {
            await SayAsync("R\r\n<Thievery>\r\n\r\nDocking\r\n[Pause]");
            await AnswerAsync(string.Empty, "pause");
            await SayAsync("(R)ob this port, (S)teal product or (Q)uit (?=Help) ");
            if (char.ToUpperInvariant(await KeyAsync()) != 'S')
            {
                Astray.Add("no S at the steal menu");
            }
            await SayAsync($"S\r\n\r\nFuel Ore   Buying    1560       0       0\r\nOrganics   Selling     34      34       0\r\n" +
                           $"Equipment  Buying    2560     {_dock[_sector]}       0\r\n\r\nWhich product? (1)Fuel Ore, (2)Organics or (3)Equipment (Q=Quit) ? ");
            if (await KeyAsync() is var product && product != '3')
            {
                if (char.ToUpperInvariant(product) != 'Q' || _dock[_sector] > 0)
                {
                    Astray.Add("not Equipment");
                }
                return;
            }
            await SayAsync($"3\r\nHow many holds of Equipment to swipe? [{_free}] ");
            await AnswerAsync(_free.ToString(System.Globalization.CultureInfo.InvariantCulture), "how many to swipe");
            if (++_tries == shortOn)
            {
                await SayAsync("There aren't that many holds of Equipment at this port!\r\n");
                return;
            }
            StoleTwiceInARow |= _lastSteal == _sector;
            _lastSteal = _sector;
            if (++_steals == bustOn)
            {
                await SayAsync("Suddenly you're Busted!\r\n");
                return;
            }
            _aboard = _free;
            _dock[_sector] -= _free;
            await SayAsync("You start your droids loading the cargo and Success!\r\nFor stealing from this port, your alignment went down by 18 point(s).\r\n");
        }

        private async Task BeamAsync()
        {
            const string list = "<Transport to Ship>\r\nShip  Sect Name                  Fighters Shields Hops Type\r\n<Q> Exit Transporter\r\n\r\n";
            await SayAsync(list + "Choose which ship to beam to (Q=Quit) ");
            if (!int.TryParse(await LineAsync(), out int ship) || ship == _ship || !_parked.ContainsKey(ship))
            {
                Astray.Add("no such ship");
                return;
            }
            _parked[_ship] = _aboard;
            _ship = ship;
            _aboard = _parked[ship];
            _sector = ship == 7 ? 100 : 200;
            await SayAsync("Security code accepted, engaging transporter control.\r\n" + list + "Choose which ship to beam to (Q=Quit) ");
            await AnswerAsync("q", "which ship, a second time");
        }

        private async Task MoveAsync()
        {
            await SayAsync("<Move>\r\nWarps to Sector(s) :  100 - 200\r\nTo which Sector ? ");
            int to = int.Parse(await LineAsync());
            Sectors.Add(to);
            if (avoided)
            {
                await SayAsync($"\r\nDANGER! You have marked sector {to} to be avoided!\r\nDo you really want to warp there? (Y/N) ");
                if (char.ToUpperInvariant(await KeyAsync()) != 'N')
                {
                    Astray.Add("warped into an avoided sector");
                }
                await SayAsync("N\r\n");
                return;
            }
            if (guarded)
            {
                await SayAsync($"\r\nSector  : {to}\r\nOption? (A,D,I,R,P,?):? ");
                if (char.ToUpperInvariant(await KeyAsync()) != 'R')
                {
                    Astray.Add("no retreat");
                }
                await SayAsync("R\r\n");
                return;
            }
            if (toll > 0)
            {
                bool retreats = toll > 100;
                foreach (char answer in retreats ? "RP" : truce ? "P" : "A")
                {
                    int theirs = answer == 'R' ? toll : 1;
                    await SayAsync($"\r\nSector  : {to} in uncharted space.\r\nFighters: {theirs:N0} (belong to Corp#2, Halcyon Syndicate) [Toll]\r\n" +
                                   "You have to destroy the fighters or pay their toll to remain in this sector.\r\n" +
                                   $"Your fighters: 27,421 vs. theirs: {theirs:N0}\r\nOption? (A,D,I,R,P,S,?):? ");
                    if (char.ToUpperInvariant(await KeyAsync()) is var given && given != answer)
                    {
                        Astray.Add($"'{given}' to {theirs} toll fighters");
                    }
                    if (answer == 'R')
                    {
                        await SayAsync("R\r\n<Retreat>\r\n");
                        continue;
                    }
                    if (answer == 'A')
                    {
                        await SayAsync("A\r\n<Attack>\r\nHow many fighters do you wish to use (0 to 7,500) [0]? ");
                        await AnswerAsync("53", "how many to send");
                        await SayAsync("You lost 9 fighter(s)\r\nYou destroyed 1 enemy fighters.\r\nYou destroyed all the fighters.\r\n");
                        continue;
                    }
                    await SayAsync("P\r\nThese fighters will let you pass for a toll of 5 credits.\r\nDo you want to pay it? ");
                    if (char.ToUpperInvariant(await KeyAsync()) != 'Y')
                    {
                        Astray.Add("toll not paid");
                    }
                    await SayAsync("Yes\r\n");
                }
                if (retreats)
                {
                    return;
                }
            }
            _sector = to;
            await SayAsync($"\r\nSector  : {to} in uncharted space.\r\nWarps to Sector(s) :  100 - 200\r\n");
        }

        private async Task AnswerAsync(string expected, string question)
        {
            if (await LineAsync() is var given && given != expected)
            {
                Astray.Add($"'{given}' to {question}");
            }
        }

        private async Task<string> LineAsync()
        {
            var given = new StringBuilder();
            for (char key; (key = await KeyAsync()) != '\r';)
            {
                given.Append(key);
                await SayAsync(key.ToString()); // the echo arrives on the prompt's line
            }
            await SayAsync("\r\n");
            return given.ToString();
        }

        private async Task<char> KeyAsync()
        {
            var buffer = new byte[64];
            while (_typed.Count == 0)
            {
                int read = await _stream.ReadAsync(buffer, _stop);
                if (read == 0)
                {
                    throw new IOException("closed");
                }
                foreach (byte value in buffer.AsSpan(0, read))
                {
                    if (value is (byte)'\r' or >= 32 and < 127) // not the telnet handshake
                    {
                        _typed.Enqueue((char)value);
                    }
                }
            }
            return _typed.Dequeue();
        }

        private async Task SayAsync(string text)
        {
            Talk.Append(text);
            await _stream.WriteAsync(Encoding.ASCII.GetBytes(text), _stop);
            await Task.Delay(2, _stop); // prompts and echoes come in pieces
        }
    }

    /// <summary>tolls.ts, which World Trade and Mass Upgrade ask at every toll fighter, in the real engine.</summary>
    [Theory]
    [InlineData("belong to Corp#2, Halcyon Syndicate", 34_999, 1, "a53")]
    [InlineData("belong to Corp#2, Halcyon Syndicate", 34_999, 5_000, "pyz")]
    [InlineData("belong to Corp#2, Halcyon Syndicate", 5, 1, "pyz")]
    [InlineData("The Cardassians", 34_999, 1, "pyz")]
    public async Task TheTradingScriptsFightTheOtherCorpsTollPost(string owner, int ours, int theirs, string typed)
    {
        string root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "LLMProxyScripts")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        string tolls = Path.Combine(root, "LLMProxyScripts", "includes", "aliases", "pink-scripts-scripts3-include", "tolls.ts");
        string script = Path.Combine(Path.GetTempPath(), $"tolls-test-{Guid.NewGuid():N}.ts");
        await File.WriteAllTextAsync(script, $"""
            setVar $Tolls~corp 0
            setTextLineTrigger TollOwner :TollOwner "(belong to Corp#"
            setTextLineTrigger TollFigs :TollFigs "You have to destroy the fighters or pay"
            pause
            :TollOwner
            gosub :Tolls~Owner
            pause
            :TollFigs
            setVar $Tolls~paid 0
            gosub :Tolls~Answer
            if ($Tolls~paid = 1)
              send "z"
            end
            halt
            include "{tolls}"
            """);
        string folder = Directory.GetCurrentDirectory();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var interpreter = new ModInterpreter { ProgramDir = Path.GetTempPath() };
        var game = new GameInstance("tolls-test", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, 0, interpreter: interpreter) { AutoReconnect = false };
        ScriptRef.SetActiveGameInstance(game);
        try
        {
            Task<TcpClient> accepting = listener.AcceptTcpClientAsync();
            await game.StartAsync();
            await game.ConnectToServerAsync();
            using TcpClient server = await accepting;
            interpreter.Load(script, true);
            Feed(interpreter, new StringBuilder(), $"Fighters: {theirs:N0} ({owner}) [Toll]\r\n" +
                "You have to destroy the fighters or pay their toll to remain in this sector.\r\n" +
                $"Your fighters: {ours:N0} vs. theirs: {theirs:N0}\r\nOption? (A,D,I,R,P,S,?):? ");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var sent = new StringBuilder();
            var buffer = new byte[64];
            while (!sent.ToString().Contains(typed, StringComparison.Ordinal))
            {
                int read = await server.GetStream().ReadAsync(buffer, stop.Token);
                Assert.True(read > 0);
                sent.Append(Encoding.ASCII.GetString(buffer, 0, read).Replace("\0", string.Empty, StringComparison.Ordinal));
            }
            Assert.DoesNotContain(typed == "pyz" ? "a" : "p", sent.ToString().Where(char.IsAsciiLetter).Select(letter => letter.ToString()));
        }
        finally
        {
            ScriptRef.SetActiveGameInstance(null);
            await game.StopAsync();
            Directory.SetCurrentDirectory(folder);
            File.Delete(script);
        }
    }
}
