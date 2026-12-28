using System.Data.Common;
using System.Text.Json;
using System.Xml.Linq;
using K4Duels;
using MySqlConnector;

int count = 0;
void Check(bool ok, string description)
{
    if (!ok) throw new Exception(description);
    Console.WriteLine($"PASS {++count}: {description}");
}
void Fails<T>(Action action, string description) where T : Exception
{
    try { action(); } catch (T) { Check(true, description); return; }
    throw new Exception(description);
}
var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
string temp = Directory.CreateTempSubdirectory("k4-duels-sql-").FullName;
try
{
    var config = ConfigFiles.Load<StorageConfig>(temp, "storage");
    var memoryAssembly = System.Reflection.Assembly.Load(File.ReadAllBytes(typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly.Location));
    var location = memoryAssembly.Location;
    Check(location == "" && Path.GetDirectoryName(location) == null, "Reproduce missing directory when loading SQLite provider from memory");
    Check(StorageConfig.NativePath(temp, location, true) == Path.Combine(temp, "runtimes/linux-x64/native/libe_sqlite3.so".Replace('/', Path.DirectorySeparatorChar))
        && StorageConfig.NativePath(null, location, true) == null, "Linux native path tolerates empty Assembly.Location");
    config.PluginDir = AppContext.BaseDirectory;
    Check(File.Exists(StorageConfig.NativePath(config.PluginDir, location, OperatingSystem.IsLinux())), "Packaged SQLite library found via plugin folder");
    var diagnostic = Database.Describe(new TypeInitializationException("test", new ArgumentNullException("path1", "secret-password")));
    Check(diagnostic.Contains("path1") && !diagnostic.Contains("secret-password"), "Report parameter without exception payload");
    Check(config.IsSqlite && File.Exists(Path.Combine(temp, "storage.jsonc")), "SQLite configuration created by default");
    var defaults = Directory.Exists(Path.Combine(root, "src/Defaults")) ? Path.Combine(root, "src/Defaults") : root;
    var sample = StorageConfig.Read<StorageConfig>(defaults, "storage.example.jsonc");
    Check(File.Exists(Path.Combine(defaults,"storage.example.jsonc")) &&
          JsonSerializer.Serialize(sample) == JsonSerializer.Serialize(config), "Sample configuration matches generated defaults");
    Fails<InvalidDataException>(() => new StorageConfig { Type = "invalid" }.Validate(), "No implicit fallback on a misspelled provider");
    Fails<InvalidDataException>(() => new StorageConfig { SqliteFile = "../test.db" }.Validate(), "Reject invalid database filename");
    Fails<InvalidDataException>(() => new StorageConfig { ServerId = "bad namespace" }.Validate(), "Validate server namespace");
    Fails<InvalidDataException>(() => new StorageConfig { Type = "mysql" }.Validate(), "Reject incomplete MySQL config");
    var mysql = new StorageConfig { Type = "MySQL", MySql = new() { Username = "duels", Database = "duels_test", Port = 3307 } };
    using (var connection = mysql.Create(temp))
    {
        Check(connection is MySqlConnection, "MySQL driver loaded");
        var parsed = new MySqlConnectionStringBuilder(connection.ConnectionString);
        Check(parsed.Port == 3307 && parsed.Database == "duels_test" && parsed.SslMode == MySqlSslMode.VerifyFull, "MySQL option mapping");
    }
    RunSuite(temp, config);
    var testServer = Environment.GetEnvironmentVariable("K4_DUELS_TEST_MYSQL");
    if (!string.IsNullOrEmpty(testServer))
    {
        Environment.SetEnvironmentVariable("K4_DUELS_MYSQL_PASSWORD", null);
        var cs = new MySqlConnectionStringBuilder(testServer);
        if (!cs.Database.StartsWith("k4_duels_test_", StringComparison.Ordinal))
            throw new InvalidOperationException("Use a disposable k4_duels_test_* schema.");
        var mysqlDir = Directory.CreateDirectory(Path.Combine(temp, "mysql")).FullName;
        RunSuite(mysqlDir, new StorageConfig { Type = "mysql", ServerId = "test_" + Guid.NewGuid().ToString("N"),
            MySql = new() { Host = cs.Server, Port = (int)cs.Port, Database = cs.Database, Username = cs.UserID,
                           Password = cs.Password, SslMode = cs.SslMode.ToString() } });
    }
    else Console.WriteLine("SKIP live MySQL (no K4_DUELS_TEST_MYSQL test schema supplied).");
    var layout = XDocument.Load(Path.Combine(root,"Content-addonmanager/panorama/layout/custom_game/k4_duels.xml"));
    TestLanguage(temp, layout);
    var ids = layout.Descendants().Attributes("id").Select(a => a.Value).ToList();
    Check(ids.Distinct().Count() == ids.Count, "Panorama IDs are unique");
    Check(layout.Descendants("Button").Single(x => (string?)x.Attribute("id") == "kd-auto")
        .ElementsAfterSelf().First().Attribute("id")?.Value == "kd-decline", "Decline toggle follows automatic acceptance");
    Check(new[] { "kd-count3", "kd-count2", "kd-count1", "kd-go" }.All(ids.Contains) &&
          layout.Descendants("Panel").Single(x => (string?)x.Attribute("id") == "kd-count")
              .DescendantsAndSelf().All(x => (string?)x.Attribute("hittest") == "false"), "Countdown and fight cue do not capture input");
    Check(layout.Descendants("Panel").Single(x => (string?)x.Attribute("id") == "kd-records")
          .Elements("Button").Count() == DuelHistory.PageSize && Enumerable.Range(0, 64).All(i =>
          ids.Contains($"kd-record{i}") && ids.Contains($"kd-record{i}-names") && ids.Contains($"kd-record{i}-date")) &&
          Enumerable.Range(0, 10).All(i => ids.Contains($"kd-line{i}-detail")), "64 dated match buttons and all detail rows");
    var pref = new Profile();
    Check(!pref.AlwaysAccept && !pref.AlwaysDecline, "Manual invitation reply by default");
    pref.AlwaysAccept = true;
    pref.AlwaysDecline = true;
    Check(!pref.AlwaysAccept && pref.Snapshot().AlwaysDecline, "Decline clears acceptance");
    pref.AlwaysAccept = true;
    Check(pref.AlwaysAccept && !pref.AlwaysDecline, "Acceptance clears decline");
    pref.AlwaysAccept = false;
    Check(!pref.AlwaysAccept && !pref.AlwaysDecline, "Turning the active toggle off restores manual mode");
    var lastPair = new Flow(true, 0);
    Check(lastPair.TimeoutResult("CT", 2, 1, 100) < 0 && lastPair.TimeoutResult("CT", 3, 100, 1) > 0 &&
          lastPair.TimeoutResult("CT", 3, 20, 20) > 0, "CT wins live timeout regardless of side order or health");
    Check(lastPair.TimeoutResult("HP", 2, 1, 2) < 0 && lastPair.TimeoutResult("DRAW", 3, 1, 1) > 0,
          "Legacy practice policies do not override the live CT timeout");
    var training = new Flow(true, 0, true);
    Check(training.TimeoutResult("HP", 2, 1, 2) > 0 && training.TimeoutResult("HP", 3, 2, 1) < 0 &&
          training.TimeoutResult("HP", 3, 1, 1) == 0 && training.TimeoutResult("DRAW", 3, 2, 1) == 0,
          "Bot practice keeps HP and draw policies");
    var deadPair = new Flow(false, 0);
    Check(new[] { "CT", "HP", "DRAW" }.All(policy => deadPair.TimeoutResult(policy, 2, 85, 10) > 0 &&
          deadPair.TimeoutResult(policy, 3, 50, 50) == 0) && !deadPair.ScoreTimeout(true),
          "Dead duel retains higher HP winner and unscored equal HP");
    Check(ids.Contains("kd-confirm") && ids.Contains("kd-auto") && ids.Contains("kd-map5") && ids.Contains("kd-hero"), "Free-play menu present");
    var xpRow = layout.Descendants("Panel").Single(x => x.Attribute("id")?.Value == "kd-xp-options");
    var xpButtons = xpRow.Elements("Button").ToArray();
    Check(xpRow.Parent?.Attribute("id")?.Value == "kd-setup" && xpRow == xpRow.Parent.Elements().Last() &&
          xpRow.ElementsBeforeSelf().Last().Descendants("Button").Last().Attribute("id")?.Value == "kd-mode3" &&
          Flow.XpChoices.SequenceEqual([0, 50, 100, 200, 400, 500]) &&
          xpButtons.Select(x => x.Attribute("id")?.Value).SequenceEqual(Flow.XpChoices.Select(x => "kd-xp" + x)),
          "Six XP buttons in order directly after mode selection");
    Check(xpButtons.All(x => x.Attribute("class")?.Value == "kd-pick" &&
          x.Descendants().All(child => child.Attribute("hittest")?.Value == "false") &&
          x.Descendants("Panel").Any(p => p.Attribute("class")?.Value.Contains("kd-check") == true) &&
          x.Descendants("Label").Single().Attribute("id")?.Value == x.Attribute("id")!.Value + "-text"),
          "XP captions and active checkmarks pass clicks to their buttons");
    var selection = new Flow(false, 0);
    Check(selection.Xp == 0 && !selection.SelectXp(200) && selection.Next(Stage.Invite, false, 1) &&
          Flow.XpChoices.All(amount => selection.SelectXp(amount) && selection.Xp == amount) &&
          !selection.SelectXp(1000) && !selection.SelectXp(-1) && selection.Xp == 500,
          "Default is no XP and only the six XP choices are selectable during setup");
    Check(selection.Next(Stage.Configure, true, 2) && !selection.SelectXp(0) && selection.Xp == 500 &&
          selection.Next(Stage.Review, false, 3) && selection.Begin(6) && selection.Xp == 500 &&
          new Flow(false, 6).Xp == 0, "Review locks the XP choice for this duel only");
    var practiceStake = new Flow(false, 0, true);
    practiceStake.Next(Stage.Invite, false, 1);
    Check(practiceStake.SelectXp(0) && !practiceStake.SelectXp(400) && practiceStake.Xp == 0 &&
          practiceStake.Next(Stage.Configure, true, 2), "Bot practice forces the empty stake");
    var wallet = new Profile { PendingXp = int.MaxValue - 10, HeldXp = 50 };
    wallet.AddPendingXp(50);
    wallet.AddPendingXp(0);
    wallet.AddPendingXp(-5);
    var walletCopy = wallet.Snapshot();
    Check(wallet.PendingXp == int.MaxValue && walletCopy.PendingXp == int.MaxValue && walletCopy.HeldXp == 50,
          "Pending and held XP stay in profile snapshots without overflow");
    bool compiled = Directory.Exists(Path.Combine(root, "Game-addonmanager"));
    Check(Arena.Files.All(name => File.Exists(Path.Combine(root, "Content-addonmanager/panorama/images/custom_game/k4_duels", name + ".png")) &&
        File.Exists(Path.Combine(root, "Content-addonmanager/panorama/images/custom_game/k4_duels", name + "_png.vtex"))), "Six source arena images and texture definitions");
    if (compiled) Check(Arena.Files.All(name => File.Exists(Path.Combine(root, "Game-addonmanager/panorama/images/custom_game/k4_duels", name + "_png.vtex_c"))), "Six compiled arena images");
    var version = XDocument.Load(Path.Combine(root, "src/K4-System-Duels.csproj")).Descendants("Version").Single().Value;
    Check(version == "0.1.1" && File.ReadAllText(Path.Combine(root,"CHANGELOG.md")).Contains("## " + version), "Version and changelog");
    Check(!new Flow(false, 0, true).Rated(true), "Practice stays unranked");
    Check(Flow.CanInvite(1,1,false,false,false) && Flow.Teams(1) == (2,3), "Two spectators are assigned opposite spawns");
    Check(Flow.CanInvite(1,2,false,false,false) && Flow.Teams(2) == (3,2) &&
          Flow.CanInvite(1,3,false,false,false) && Flow.Teams(3) == (2,3), "Existing spectator vs dead player choices preserved");
    Check(!Flow.CanInvite(2,1,false,false,false) && !Flow.CanInvite(2,2,false,false,false) &&
          !Flow.CanInvite(1,1,true,true,true) && !Flow.CanInvite(1,1,false,true,false) &&
          Flow.CanInvite(3,2,true,true,true), "Live and same-team restrictions preserved");
    var match = new Flow(false, 0);
    Check(!match.CanPlayDuringBreak(true, 8) && match.Next(Stage.Invite,false,1) && !match.CanPlayDuringBreak(true, 8) &&
          match.Next(Stage.Configure,true,2) && !match.CanPlayDuringBreak(true, 8), "No extension for pending invitations and terms");
    Check(match.Next(Stage.Review,false,3) && !match.CanPlayDuringBreak(false, 8) && match.CanPlayDuringBreak(true, 8) &&
          match.FightDeadline == 36, "Only a teleported pair continues during round break, including countdown");
    Check(match.Begin(6.125) && match.FightDeadline == 36.125 && match.CanPlayDuringBreak(true, 8), "Fight deadline follows actual release from countdown");
    Check(match.ElapsedMs(6) == 0 && match.ElapsedMs(8.5) == 2375 && match.ElapsedMs(36.2) == 30000,
        "Duration measured from actual fight start, excluding countdown and late timeout poll");
    TestRoundBreak();
    TestRoundClock();
    TestRoundCredit();
    TestArenaIsolation();
    var delay = new RestartWindow(7);
    Check(delay.Extended == 37 && delay.Original == 7 && delay.Deadline(12,null) == null, "7 plus 30, no clock edits while the main round is active");
    delay.RoundEnded(10);
    delay.RoundEnded(12);
    Check(delay.Deadline(12,null) == 17 && delay.Deadline(22,null) == 22.25f, "Early finish keeps the original break, later finish releases promptly");
    Check(delay.Deadline(12, match.FightDeadline) == 36.375f &&
          delay.Deadline(13, 30) == 30.25f && delay.Extended == 37, "Parallel fights share one delay and use the latest remaining deadline");
    var customDelay = new RestartWindow(4.5f);
    Check(customDelay.Extended == 34.5f && customDelay.Original == 4.5f, "Fractional server delay is retained");
    Check(Flow.MainWinner(false,true,false,false) == 0 && Flow.MainWinner(true,true,true,false) == 0 &&
          Flow.MainWinner(true,false,true,true) == 0 && Flow.MainWinner(true,false,true,false) == 3 &&
          Flow.MainWinner(true,true,false,false) == 2, "No early win with spectators alone, both teams alive or a bomb awaiting defuse");
    Check(Options.Headshot(true, false, false) && !Options.Headshot(false, false, false), "Head-only rule");
    var live = new Flow(true, 0);
    Check(live.ReturnGear(true, 1) && live.ReturnGear(true, 0) && !live.ReturnGear(true, -1) &&
          live.ReturnGear(false, 0), "Live survivor restores the pre-duel loadout on win, draw and interruption only");
    Check(!match.ReturnGear(true, 1) && !match.ReturnGear(true, 0) && !match.ReturnGear(false, 0),
        "Temporary participants never keep arena gear, including during the restart delay");
    Check(match.Rated(true) && !match.Rated(false), "Only scored PvP results affect duel statistics");
    var practice = new Flow(true, 0, true);
    Check(practice.Next(Stage.Invite, false, 1) && practice.Next(Stage.Configure, true, 2) &&
          practice.Next(Stage.Review, false, 3) && practice.Begin(6) && !practice.Rated(true) &&
          practice.ReturnGear(true, 1), "Bot practice returns live gear without affecting duel statistics");
    var prompt = new KnifePrompt();
    Check(prompt.Remaining(101,102,12) == 50 && prompt.Remaining(102,101,14.5) == 25 &&
          prompt.Remaining(101,102,17) == 0 && prompt.Remaining(101,102,18) == 0,
          "The same two players share one five-second prompt, independent of order");
    Check(prompt.Remaining(102,103,19) == 50, "A new last opponent produces a fresh prompt");
    prompt.Hide();
    Check(prompt.Remaining(103,102,20) == 0, "Cancellation or bomb planting hides a pending prompt");
    prompt.Reset();
    Check(prompt.Remaining(101,102,21) == 50, "Round reset re-enables the same pairing");
    var sequence = new Hits();
    Check(!sequence.Add(true, 1) && !sequence.Add(false, 1.5) && sequence.Count == 0 &&
          !sequence.Add(true, 2) && !sequence.Add(true, 4) && sequence.Count == 1 &&
          !sequence.Add(true, 4.5) && !sequence.Add(true, 5) && !sequence.Add(true, 5.5) &&
          sequence.Add(true, 6) && sequence.Count == 0, "Only five consecutive knife impacts open an invitation");
    Console.WriteLine($"All {count} checks passed.");
}
finally
{
    if (Path.GetFileName(temp).StartsWith("k4-duels-sql-", StringComparison.Ordinal) &&
        Path.GetDirectoryName(temp) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
        Directory.Delete(temp, true);
}

void TestRoundClock()
{
    Flow Start(bool live, bool bot = false)
    {
        var f = new Flow(live, 0, bot);
        if (!f.Next(Stage.Invite, false, 1) || !f.Next(Stage.Configure, true, 2) ||
            !f.Next(Stage.Review, false, 3) || !f.Begin(6.125)) throw new Exception("Test setup failed");
        return f;
    }
    var live = Start(true);
    var isolated = Start(false);
    var training = Start(true, true);
    Check(live.IsRoundFight && live.Until > 180 && live.SecondsLeft(36.125) == 0 &&
          live.ElapsedMs(87.5) == 81375, "Live PvP has no local timeout and records the actual duration past 30s");
    Check(new[] { isolated, training }.All(f => !f.IsRoundFight && f.Until == 36.125 &&
          f.SecondsLeft(6.125) == 30 && f.ElapsedMs(90) == 30000), "Menu duels and bot practice still last 30s");
    Check(!live.HoldsRestart(true) && !training.HoldsRestart(true) && isolated.HoldsRestart(true) &&
          !isolated.HoldsRestart(false), "A parallel live duel cannot keep another arena's restart extension");
    Check(live.RoundTimeout(12, false, false) && live.RoundTimeout(8, false, true) &&
          !live.RoundTimeout(12, true, true) && !live.RoundTimeout(7, false, true) &&
          !live.RoundTimeout(16, false, true) && !isolated.RoundTimeout(12, false, true),
          "Native TargetSaved and fallback CT timeout settle the live fight without overriding kills or other objectives");
    Check(live.ReturnGear(true, -1, true) && live.ReturnGear(true, 1, true) &&
          live.ProtectSurvivors(true, true, false) && live.ProtectSurvivors(false, true, false) &&
          !isolated.ReturnGear(true, 1, true) && !isolated.ProtectSurvivors(true, true, false),
          "Both timeout survivors get gear and damage protection, even the losing T, without granting arena gear");
    Check(Flow.ExtraSeconds(30) == 0 && Flow.ExtraSeconds(10) == 20 && Flow.ExtraSeconds(71) == 0,
          "At actual unfreeze, a 10s clock becomes 30s and a long clock stays unchanged");
    foreach (var left in new[] { .125, 1.0, 10, 29.99, 30, 32, 33, 33.25, 45, 80, 135 })
    {
        double remaining = left + Flow.ExtraSeconds(left, Flow.Start) - Flow.Start - .078125;
        double actual = remaining + Flow.ExtraSeconds(remaining);
        Check(actual >= 30 && (left < 33.078125 ? actual < 31 : actual == remaining),
              $"At least 30 seconds from the first unlocked shot, {left}s remaining at confirmation");
    }
}

void TestRoundCredit()
{
    var paid = new ArenaCash(2000);
    paid.OnRoundEnd(2000);
    paid.OnRoundEnd(4400);
    Check(paid.Balance == 4400, "Round award survives arena cleanup even when paid after round_end");
    var killed = new ArenaCash(1250);
    killed.OnDeath(1550);
    killed.OnRoundEnd(3950);
    killed.OnRoundEnd(3950);
    Check(killed.Balance == 3650, "Same-tick arena kill bonus is excluded and the round award is retained once");
    paid.OnDeath(4700);
    paid.OnRoundEnd(4700);
    Check(paid.Balance == 4400, "Arena kill after a round payout cannot change the saved balance");
    // One remaining temporary CT in an arena while the last real CT dies at 5:8.
    int winner = Flow.MainWinner(true, true, false, false);
    var credit = new RoundCredit(winner, 9, 14, 8, 5);
    int score = 8;
    if (credit.Confirm(2, 9) && credit.TrySettle(14, score, 5)) score++;
    Check(winner == 2 && score == 9 && !credit.TrySettle(14, 8, 5), "5:8 becomes 5:9 exactly once after confirmed T elimination win");
    var ct = new RoundCredit(3, 8, 14, 8, 5);
    Check(ct.Confirm(3, 8) && ct.TrySettle(14, 8, 5), "A missing CT point is repaired symmetrically");
    foreach (var (team, reason, round, t, c) in new[] { (3,8,14,8,6), (3,8,14,9,5), (3,8,15,8,5),
                                                         (2,9,14,8,5), (3,12,14,8,5), (0,10,14,8,5) })
    {
        var pending = new RoundCredit(3, 8, 14, 8, 5);
        pending.Confirm(team, reason);
        Check(!pending.TrySettle(round, t, c), $"Respect engine score, round and exact result ({team}/{reason}/{round}/{t}:{c})");
    }
    Check(!new RoundCredit(3, 8, 14, 8, 5).TrySettle(14, 8, 5), "No point after a vetoed request");
    Check(Flow.MainWinner(true, false, true, true) == 0 && Flow.MainWinner(true, true, false, true) == 2 &&
          Flow.MainWinner(true, false, false, true) == 2 && Flow.MainWinner(true, false, false, false) == 0,
          "C4 still requires a defuse while a CT survives, even if all Ts have died");
}

void TestRoundBreak()
{
    var window = new RoundWindow();
    window.Protect(0x101);
    window.Protect(0x102);
    Check(window.Protected(0x101) && window.Protected(0x102) && !window.Protected(0x103) && !window.Protected(0x8101),
        "Both drawn pawns are protected without protecting bystanders or a reused entity index");
    window.Reset();
    Check(!window.Protected(0x101) && !window.Protected(0x102), "The next round removes protection for both players");

    Check(Flow.ExtraSeconds(33, Flow.Start) == 0 && Flow.ExtraSeconds(45, Flow.Start) == 0 &&
          Flow.ExtraSeconds(1.25, Flow.Start) == 32, "Reserve the countdown only while it is still pending");
    foreach (bool live in new[] { false, true })
    {
        var duel = new Flow(live, 0);
        Check(duel.Next(Stage.Invite, false, 1) && duel.SelectXp(100) && duel.Next(Stage.Configure, true, 2) &&
              duel.Next(Stage.Review, false, 3), "Confirm a challenge with a stake");
        int[] normalEnds = [1, 7, 8, 9, 10, 12];
        Check(normalEnds.All(reason => duel.CanPlayDuringBreak(true, reason) == !live) &&
              !duel.CanPlayDuringBreak(false, 8), "Only teleported menu duels can finish in the break");
        Check(duel.Begin(6) && normalEnds.All(reason => duel.CanPlayDuringBreak(true, reason) == !live) &&
              new[] {16,17,18}.All(reason => !duel.CanPlayDuringBreak(true, reason)),
              "A restart or surrender cancels even a confirmed fight");
        Check(duel.ScoreTimeout(true) == live && duel.Rated(duel.ScoreTimeout(true)) == live &&
              duel.ReturnGear(duel.ScoreTimeout(true), 0) == live && duel.Xp == 100,
              "At equal HP only a live challenge can have a scored timeout");
        Check(duel.ScoreTimeout(false) && duel.Rated(duel.ScoreTimeout(false)),
              "Different HP still decides the duel in both cases");
    }

    var delay = new RestartWindow(0);
    delay.RoundEnded(3);
    Check(delay.Extended == 30 && delay.Deadline(3, 36) == 36.25f && delay.Deadline(9, null) == 9.25f,
        "Even a zero server delay permits a late countdown, and releases promptly after the last fight");
}

void TestArenaIsolation()
{
    var window = new RoundWindow();
    int[] teamOutcomes = [8, 9, 10];
    bool Block(int reason, bool cleanup = false) => window.BlockArenaEnd(reason, cleanup, timeExpired: false);
    Check(teamOutcomes.All(r => !Block(r)) && !window.BlockElimination(true, false),
        "An ordinary round never skips scoring");

    foreach (var (hasT, hasCT) in new[] { (false, true), (true, false), (false, false) })
    {
        window.Reset();
        window.ObserveMap(hasT, hasCT);
        window.HasArena = true;
        Check(window.ArenaOnlySide && Flow.MainWinner(window.HadBothTeams, hasT, hasCT, false) == 0,
            $"A team present only on the arena cannot lose the map (T={hasT}, CT={hasCT})");
        Check(teamOutcomes.All(r => Block(r, cleanup: true) && Block(r)),
            "Reject team wins and round draws during and after both spectator transfers");
        int score = 1;
        foreach (bool removing in new[] { true, true, false })
        {
            if (window.BlockElimination(removing, false)) continue;
            score++; // The engine adds the point before calling TerminateRound.
        }
        Check(score == 1, "Two spectator transfers and a later check cannot award points to the surviving side");
        Check(!window.BlockElimination(false, true) && !window.BlockArenaEnd(10, false, timeExpired: true),
            "The main round still ends on its own time limit");
        Check(new[] { 1, 7, 11, 12, 13, 16, 17, 18 }.All(r => !Block(r, true)),
            "Bomb, rescue, time limit, restart and surrender are never intercepted");
        window.ObserveMap(true, true);
        window.ObserveMap(hasT, hasCT);
        Check(window.HadBothTeams && teamOutcomes.All(r => !Block(r)) && !window.BlockElimination(false, false),
            "Real reinforcements restore map elimination even if one side subsequently dies");
        Check(window.BlockElimination(true, false) && teamOutcomes.All(r => Block(r, cleanup: true)),
            "Technical deaths still cannot decide a round with real teams");
    }
    window.Reset();
    Check(!window.HasArena && !window.HadBothTeams && !Block(10, true),
          "The next round forgets the previous arena");
}

void TestLanguage(string temp, XDocument xml)
{
    var dir = Directory.CreateDirectory(Path.Combine(temp, "migration")).FullName;
    string old = Path.Combine(dir, "config.json");
    File.WriteAllText(old, """{"creators":[76561198998765432],"InviteCooldown":0,"Extra":123}""");
    File.WriteAllText(Path.Combine(dir,"storage.json"), """{"Type":"mysql","MySql":{"Username":"test","Password":"A//B;{}Привет"},"ServerId":"Private"}""");
    var settings = ConfigFiles.Load<Settings>(dir, "config");
    var cfg = ConfigFiles.Load<StorageConfig>(dir, "storage");
    var file = Path.Combine(dir,"config.jsonc");
    Check(settings.Language == "ru" && settings.InviteCooldown == 0 && settings.Creators.Single() == 76561198998765432 &&
          settings.ArenaMargin == 550 && File.Exists(old), "Legacy settings merged with new defaults");
    Check(!cfg.IsSqlite && cfg.MySql.Port == 3306 && cfg.MySql.Username == "test" && cfg.MySql.Password == "A//B;{}Привет" &&
          cfg.ServerId == "Private", "Nested MySQL settings survive migration, including slashes in strings");
    Check(File.ReadAllText(file).Contains("//") && File.ReadAllText(file).Contains("Extra") &&
        File.ReadAllText(Path.Combine(dir,"storage.jsonc")).Contains("//"), "JSONC comments and unknown properties preserved");
    var edited = "{ // custom\n \"Language\":\"en\", \"InviteCooldown\":11, \"VictoryXp\":50, }";
    File.WriteAllText(file, edited);
    var existing = ConfigFiles.Load<Settings>(dir,"config");
    Check(new[] { settings, existing }.All(s => s.LiveTimeoutResult == "CT" && s.FreeLookBeforeStart && s.HistoryDays == 7),
        "Old and new configuration defaults for live duels, free look and retention");
    Check(settings.MinPlayers == 4 && existing.MinPlayers == 4,
          "Legacy JSON and existing JSONC default to four players for XP");
    foreach (bool live in new[] { false, true })
    {
        var free = new Flow(live, 0);
        free.UpdatePopulation(3, existing.MinPlayers);
        Check(free.Next(Stage.Invite, false, 1) && free.SelectXp(0) &&
              Flow.XpChoices.Where(n => n > 0).All(n => !free.SelectXp(n)) &&
              free.Next(Stage.Configure, true, 2) && free.Next(Stage.Review, false, 3) &&
              free.Begin(6) && free.Xp == 0, $"Low population allows a complete no-XP duel (live={live})");
    }
    Check(existing.InviteCooldown == 11 && File.ReadAllText(file) == edited,
        "User JSONC takes priority and is never rewritten");
    const string obsolete = """{"ContinueDuelNextRound":true,"RespawnGraceSeconds":5,"MinPlayers":7}""";
    File.WriteAllText(file, obsolete);
    var upgraded = ConfigFiles.Load<Settings>(dir, "config");
    Check(upgraded.MinPlayers == 7 && File.ReadAllText(file) == obsolete &&
          JsonSerializer.Serialize(upgraded) == JsonSerializer.Serialize(new Settings { MinPlayers = 7 }),
          "Retired options are ignored without rewriting the existing server configuration");
    var template = ConfigFiles.Resource("config.example.jsonc");
    Check(!template.Contains("ContinueDuelNextRound") && !template.Contains("RespawnGraceSeconds"),
          "The packaged settings only describe supported options");
    File.WriteAllText(file, """{"LiveTimeoutResult":"Draw","FreeLookBeforeStart":false,"HistoryDays":21}""");
    var tuned = ConfigFiles.Load<Settings>(dir, "config");
    Check(tuned.LiveTimeoutResult == "DRAW" && !tuned.FreeLookBeforeStart && tuned.HistoryDays == 21,
          "Draw, view lock and retention can be configured independently");
    Check(new Settings { LiveTimeoutResult = " hp " }.LiveTimeoutResult == "HP" &&
        new Settings { LiveTimeoutResult = "other", HistoryDays = -1 } is { LiveTimeoutResult: "CT", HistoryDays: 7 },
        "Case insensitive policy and safe fallback for invalid settings");
    File.WriteAllText(file, """{"MinPlayers":6}""");
    var threshold = ConfigFiles.Load<Settings>(dir, "config");
    var declining = new Flow(false, 0);
    declining.Next(Stage.Invite, false, 1);
    declining.UpdatePopulation(6, threshold.MinPlayers);
    Check(threshold.MinPlayers == 6 && !declining.XpRestricted && declining.SelectXp(50) &&
          declining.UpdatePopulation(5, threshold.MinPlayers) && declining.Xp == 0 && !declining.SelectXp(50),
          "Falling below the configured minimum clears the choice and rejects stale clicks");
    declining.UpdatePopulation(6, threshold.MinPlayers);
    Check(declining.Xp == 0 && !declining.XpRestricted, "Population recovery never restores a previous choice");
    foreach (bool countdown in new[] { false, true })
    {
        var pending = new Flow(false, 0);
        pending.Next(Stage.Invite, false, 1);
        pending.SelectXp(50);
        pending.Next(Stage.Configure, true, 2);
        if (countdown) pending.Next(Stage.Review, false, 3);
        Check(pending.UpdatePopulation(3, existing.MinPlayers) && pending.Xp == 0 &&
              !pending.UpdatePopulation(3, existing.MinPlayers), $"Reset only once during {pending.Stage}");
    }
    declining.UpdatePopulation(1, 0);
    Check(!declining.XpRestricted, "Zero disables the XP population limit");
    Check(!ConfigFiles.Resource("config.example.jsonc").Contains("VictoryXp") &&
          !JsonSerializer.Serialize(existing).Contains("VictoryXp"),
          "VictoryXp is ignored in existing configs and absent from the defaults");
    var warnings = new List<string>();
    var plugin = Path.Combine(temp, "plugin");
    Directory.CreateDirectory(Path.Combine(plugin,"Lang"));
    Directory.CreateDirectory(Path.Combine(dir,"Lang"));
    File.WriteAllText(Path.Combine(dir,"Lang","custom.jsonc"), """{"menu.title":"Custom"}""");
    File.WriteAllText(Path.Combine(plugin,"Lang","en.jsonc"), """{"menu.title":"New"}""");
    File.WriteAllText(Path.Combine(dir,"Lang","en.jsonc"), ConfigFiles.Resource("en.jsonc"));
    Check(Language.Load(plugin,"custom",warnings.Add,dir).Get("menu.title") == "Custom" &&
        Language.Load(plugin,"en",warnings.Add,dir).Get("menu.title") == "New", "Plugin Lang imports missing translations only");
    Check(Language.Load(plugin,"en",warnings.Add,dir).Get("setup.roundClock") == "Round clock (min. 30 s)",
          "An old custom English file receives the new label from embedded defaults");
    var ru = Language.Load(dir,"ru",warnings.Add);
    var en = Language.Load(dir,"en",warnings.Add);
    var a = StorageConfig.Read<Dictionary<string,string>>(dir,"Lang/ru.jsonc");
    var b = StorageConfig.Read<Dictionary<string,string>>(dir,"Lang/en.jsonc");
    Check(warnings.Count == 0 && a.Count >= 200 && a.Keys.ToHashSet().SetEquals(b.Keys), "Both language packs complete, placeholders valid");
    Check(ru.Get("setup.roundClock") == "До конца раунда (мин. 30 с)" &&
          en.Get("setup.roundClock") == "Round clock (min. 30 s)", "Live review shows the round clock in both languages");
    Check(ru.Get("setup.minPlayersXp", 3, 4).Contains("3 из 4") && en.Get("setup.minPlayersXp", 3, 4).Contains("3 of 4"),
          "Both setup translations show current and required player counts");
    Check(ru.Get("setup.noXp") == "Без опыта" && en.Get("setup.noXp") == "No XP" &&
          ru.Get("setup.xp") == "Опыт" && en.Get("setup.xp") == "Experience", "XP labels for setup and review");
    var stakeKeys = new[] { "chat.stakeHeld", "chat.stakeFailed", "chat.stakeLow", "chat.stakeUnavailable", "chat.stakeWon",
                            "chat.stakeLost", "chat.stakeReturned", "chat.xpPending", "chat.xpPaid", "error.stakeLow" };
    Check(stakeKeys.All(k => a.ContainsKey(k) && b.ContainsKey(k)) &&
          ru.Get("chat.stakeHeld", 100).Contains("100") && en.Get("chat.stakeWon", 200).Contains("200") &&
          ru.Get("chat.xpPending", 500).Contains("500") && en.Get("chat.xpPaid", 50).Contains("50") &&
          !a.ContainsKey("chat.reward") && !b.ContainsKey("chat.reward"),
          "Stake messages are localized and include XP");
    Check(en.Get("chat.invite","Hero {1}").Contains("Hero {1} challenges") && ru.Get("arena.free",2,3) == "Свободно 2 из 3",
        "Chat and count placeholders formatted without reinterpreting names");
    var original = DuelRecord.Import(1, "Я", 0, "Кот  ·  Рыжий  ·  Нож  ·  Победа", DuelHistory.NowMs);
    Check(original.Pair == "Я  VS  Кот  ·  Рыжий" && en.Get("weapon." + original.Terms.Weapon) == "Knife" &&
        original.Date == "—" && original.Outcome == 1, "Legacy names survive embedded separators, with no fabricated date");
    Check(ru.Get("duel.go") == "В БОЙ!" && ru.Get("history.dead") == "Мёртвые" && ru.Get("history.live") == "1 на 1" &&
        en.Get("history.xp", 50, "+50").Contains("+50 XP"), "Localized duel history, net XP and fight cue");
    var ids = xml.Descendants().Attributes("id").Select(x => x.Value).ToHashSet();
    foreach (var lang in new[] { ru, en })
    {
        var start = lang.Get("chat.started", "Rimmer", "Rival", "AWP", lang.Get("mode.1"), "");
        var end = lang.Get("chat.duelWon", "Rimmer", "Rival", "AWP", lang.Get("mode.1"));
        var tied = lang.Get("chat.duelTied", "Rimmer", "Rival", "AWP", lang.Get("mode.1"));
        Check(new[] { "Rimmer", "Rival", "AWP", lang.Get("mode.1") }
                .All(word => start.Contains(word) && end.Contains(word) && tied.Contains(word)) &&
              end != tied && !end.Contains("XP") && !tied.Contains("XP"),
            "Win and draw announcements include both players, weapon and mode without XP rewards");
    }
    Check(new[] { "kd-tip", "kd-tip-title", "kd-tip-body", "kd-tip-clock", "kd-tip-fill" }.All(ids.Contains)
          && xml.Descendants("Panel").Single(x => x.Attribute("id")?.Value == "kd-tip").DescendantsAndSelf()
              .All(x => x.Attribute("hittest")?.Value == "false"), "Knife prompt has a clock and bar, without input capture");
    var markerIds = from team in new[] { "ct", "t" } from slot in Enumerable.Range(0,10).Select(n => n.ToString()).Append("list")
                    select $"kd-{team}-{slot}";
    Check(markerIds.All(id => ids.Contains(id) && ids.Contains(id + "-name") && ids.Contains(id + "-label")) &&
          ids.Contains("kd-agree") && ids.Contains("kd-fight") && ids.Contains("kd-cancel"),
          "Both team rows, large-team labels and both confirmation dialogs are present");
    Check(Language.Labels.All(x => a.ContainsKey(x.Key) && ids.Contains("kd-" + x.Group) && ids.Contains("kd-" + x.Id)) &&
          Language.Labels.Length == ids.Count(i => i.StartsWith("kd-tr-")), "All localized Panorama labels mapped");
    Check(xml.Descendants("Label").All(x => x.Attribute("text")?.Value is "{s:v}" or "»" or "×" || x.Attribute("text")!.Value.StartsWith('!')),
          "No fixed menu captions in layout");
    var close = xml.Descendants("Button").Single(x => x.Attribute("id")?.Value == "kd-close");
    Check(close.Descendants("Label").Any(x => x.Attribute("text")?.Value == "×" &&
        x.Attribute("hittest")?.Value == "false"), "Close glyph is independent of SVG and passes clicks to the button");
    var styles = File.ReadAllText(Path.Combine(root,"Content-addonmanager/panorama/styles/custom_game/k4_duels.css"));
    Check(styles.Contains("overflow:squish scroll") && styles.Contains("@keyframes 'kd-count-pulse'") &&
        styles.Contains(".kd-box.passive .kd-footer { visibility:collapse; }"), "Scrolled list, animated countdown and passive result card");
    var icons = xml.Descendants().Attributes("class").SelectMany(a => a.Value.Split(' '))
        .Where(c => c.StartsWith("ic-")).Distinct().ToArray();
    Check(styles.Contains("#kd-close { border:2px solid #ff6569;") && styles.Contains("#kd-close:hover") &&
          !styles.Contains(".vsvg"), "Close button always outlined and no SVG icons referenced");
    Check(icons.Length >= 12 && icons.All(c =>
    {
        var icon = c[3..];
        var src = Path.Combine(root,"Content-addonmanager/panorama/images/custom_game/k4_duels",icon);
        var png = File.ReadAllBytes(src+".png");
        return styles.Contains("."+c+" {") && styles.Contains("/"+icon+"_png.vtex") &&
            png.Length > 32 && png[19] == 64 && png[23] == 64 && png[25] == 6 &&
            File.ReadAllText(src+"_png.vtex").Contains("/"+icon+".png") &&
            (!Directory.Exists(Path.Combine(root, "Game-addonmanager")) || File.Exists(Path.Combine(root,"Game-addonmanager/panorama/images/custom_game/k4_duels",icon+"_png.vtex_c")));
    }), "Panorama icons are 64 px RGBA textures with matching texture definitions");
    File.WriteAllText(Path.Combine(dir,"Lang","en.jsonc"), """{"menu.title":"My duels","chat.invite":"Oops {8}"}""");
    var custom = Language.Load(dir,"en",warnings.Add);
    Check(custom.Get("menu.title") == "My duels" && custom.Get("menu.top") == ru.Get("menu.top") &&
          custom.Get("chat.invite","A") == ru.Get("chat.invite","A") && warnings.Count == 1, "Missing and invalid phrases fall back individually");
    File.WriteAllText(Path.Combine(dir,"Lang","en.jsonc"), "{");
    Check(Language.Load(dir,"en",warnings.Add).Get("menu.title") == ru.Get("menu.title") && warnings.Count == 2,
          "Damaged language file falls back to Russian");
}

void RunSuite(string dir, StorageConfig config)
{
    Console.WriteLine("Provider " + config.Type);
    const ulong id = 76561198998765432;
    var db = new Database(dir, config);
    var legacyPlayers = Path.Combine(dir, "players.json");
    var legacyArenas = Path.Combine(dir, "arenas.json");
    var t = new Point(-12.125f, 27, -530, -6.5f, 91);
    var ct = new Point(180.5f, 0, -533, 10.1f, 271);
    var court = new Arena(t, ct);
    var cascade = new Arena(ct, t, "Каскад", "cascade");
    var player = new Profile { Name = "О'Брайен 🎮", Tips = false, Remember = true, AlwaysAccept = true, LastArena = "Каскад", Last = new(7,Kit.Helmet,Mode.Head), PendingXp = 75, HeldXp = 25 };
    for (int i = 0; i < 13; i++)
    {
        player.Record(i % 2 == 0 ? 1 : -1);
        player.LegacyHistory.Add($"Игрок {i}  ·  M4A1-S  ·  " + (i % 2 == 0 ? "Победа" : "Поражение"));
    }
    var source = JsonSerializer.Serialize(new Dictionary<ulong,Profile> { [id] = player });
    File.WriteAllText(legacyPlayers, source);
    File.WriteAllText(legacyArenas, "{");
    Fails<JsonException>(() => db.Initialize(), "Invalid JSON aborts migration");
    var maps = JsonSerializer.Serialize(new { de_old = new { T = t, CT = ct }, de_mirage = new[] { cascade, court }, de_empty = new { T = t } });
    File.WriteAllText(legacyArenas, maps);
    var first = db.Initialize();
    var profile = first.Players[id];
    Check(profile.Name == player.Name && profile.Wins == 7 && profile.Losses == 6, "Unicode name and full SteamID64");
    Check(profile.Last == player.Last && profile.AlwaysAccept && !profile.Tips && profile.LastArena == "Каскад", "Preferences and selection restored");
    Check(profile.PendingXp == 75 && profile.HeldXp == 25, "Pending and held XP survive legacy JSON import");
    Fails<InvalidDataException>(() => new GameData { Players = { [id] = new Profile { Name = "Bad", PendingXp = -1 } } }.Validate(),
        "Reject negative pending XP");
    Fails<InvalidDataException>(() => new GameData { Players = { [id] = new Profile { Name = "Bad", HeldXp = -1 } } }.Validate(),
        "Reject negative held XP");
    Check(first.Matches.Count == 13 && first.Matches.Values.Reverse().Select(x => x.Legacy).SequenceEqual(player.LegacyHistory) &&
          profile.LegacyHistory.Count == 0, "Imported history keeps all rows in order and leaves the profile light");
    Check(first.Maps["de_old"].Single() == court && first.Maps["de_empty"].Single().CT == null, "Legacy and partial spawn pairs");
    Check(first.Maps["de_mirage"].SequenceEqual(new[] { cascade, court }), "Map order, orientation and images");
    Check(File.ReadAllText(legacyPlayers) == source && File.ReadAllText(legacyArenas) == maps, "Import preserves originals");
    var q = new SaveQueue(db);
    profile.Wins = 20;
    profile.AlwaysDecline = true;
    profile.PendingXp = 125;
    profile.HeldXp = 30;
    q.Player(id, profile);
    profile.Wins = 99;
    profile.PendingXp = 999;
    profile.HeldXp = 77;
    q.Map("de_old", []);
    q.Map("de_mirage", [cascade]);
    List<string> errors = [];
    q.Poll(errors.Add);
    q.Flush(errors.Add);
    var second = db.Initialize();
    Check(second.Players[id].AlwaysDecline && !second.Players[id].AlwaysAccept && second.Matches.Count == 13,
        "Decline preference persists without replacing any matches");
    Check(errors.Count == 0 && second.Players[id].Wins == 20 && second.Players[id].PendingXp == 125 && second.Players[id].HeldXp == 30,
          "Queued write is an independent snapshot");
    profile.PendingXp = 0;
    profile.HeldXp = 0;
    q.Player(id, profile);
    q.Flush(errors.Add);
    Check(errors.Count == 0 && db.Initialize().Players[id].PendingXp == 0 && db.Initialize().Players[id].HeldXp == 0,
          "Cleared pending and held XP are saved");
    Check(!second.Maps.ContainsKey("de_old") && second.Maps["de_mirage"].Single() == cascade && second.Maps.ContainsKey("de_empty"), "Delete map and arena without importing them again");
    var other = new StorageConfig { ImportJson = false, ServerId = "b" + Guid.NewGuid().ToString("N"), Type = config.Type, MySql = config.MySql };
    var separate = new Database(dir, other);
    Check(separate.Initialize().Empty, "Independent ServerId with disabled import");
    separate.Write(new GameData { Players = { [id] = new Profile { Name = "B" } } });
    Check(db.Initialize().Players[id].Name == player.Name && separate.Initialize().Players[id].Name == "B", "Separate profile scopes");
    q.Player(id, new Profile { Name = "First" });
    q.Poll(errors.Add);
    q.Player(id, new Profile { Name = "Second" });
    q.Player(id, new Profile { Name = "Third" });
    q.Flush(errors.Add);
    Check(errors.Count == 0 && db.Initialize().Players[id].Name == "Third", "Coalesced writes keep latest record");
    var batch = new GameData { Players = { [id] = player }, Maps = { ["de_mirage"] = [court, cascade] } };
    db.Journal(batch);
    var replay = db.Initialize();
    Check(replay.Players[id].Wins == 7 && replay.Maps["de_mirage"].Length == 2 && !File.Exists(db.RecoveryPath), "Interrupted batch replays on restart");
    db.Write(batch);
    db.Write(batch);
    Check(db.Initialize().Matches.Count == 13, "Idempotent replay without duplicate legacy history");
    long stamp = DuelHistory.NowMs;
    var record = new DuelRecord("fight", stamp, id + 1, id + 2, "Игрок 1", "Игрок 2", "de_dust2", "Импульс",
        new(1, Kit.Helmet, Mode.NoScope), 81375, 100, true, -1, false);
    for (int n = 0; n < 129; n++) q.Match(record with { Id = "game" + n, RecordedAt = stamp - n });
    q.Match(record with { Id = "expired", RecordedAt = DuelHistory.Cutoff(stamp, 8) });
    q.Match(record with { Id = "older", RecordedAt = DuelHistory.Cutoff(stamp, 2), Outcome = null, Live = false });
    q.Flush(errors.Add);
    var all = db.Initialize();
    Check(all.Matches.Count == 13 + 129 + 1 && !all.Matches.ContainsKey("expired") &&
        all.Matches["game0"] == record with { Id = "game0" } && all.Matches["older"].Outcome == null,
        "SQLite/MySQL match metadata, unscored bouts and default 7-day expiration");
    var timeline = new DuelHistory();
    foreach (var duel in all.Matches.Values) timeline.Add(duel);
    long cutoff = stamp - 128;
    var p1 = timeline.Read(id + 1, 0, cutoff);
    var p2 = timeline.Read(id + 1, 1, cutoff);
    var p3 = timeline.Read(id + 2, 9, cutoff);
    Check(p1.Pages == 3 && p1.Rows.Length == 64 && p2.Rows.Length == 64 && p3.Rows.Length == 1 && p3.Page == 2 &&
          p1.Rows.Concat(p2.Rows).Concat(p3.Rows).Select(x => x.Id).SequenceEqual(Enumerable.Range(0, 129).Select(i => "game" + i)),
          "129 duels shared by both players paginate 64/64/1, newest first");
    Check(record.Delta(id + 1) == -100 && record.Delta(id + 2) == 100 && (record with { Outcome = 0 }).Delta(id + 2) == 0 &&
        timeline.Read(id + 3, 0, cutoff).Rows.Length == 0, "Signed personal net XP, draw and unrelated profile");
    Check(timeline.Prune(cutoff) && !timeline.Prune(cutoff) && timeline.Read(id + 2, 0, 0).Pages == 3 &&
        timeline.Prune(stamp + 1) && timeline.Read(id + 1, 0, 0).Pages == 0, "Runtime pruning removes both player references");
    var trimmed = new Database(dir, config, 1).Initialize();
    Check(!trimmed.Matches.ContainsKey("older") && trimmed.Matches.Count == 142 && separate.Initialize().Matches.Count == 0,
        "Custom retention applies within the server scope");
    var repeat = new GameData { Matches = { [record.Id] = record } };
    db.Write(repeat);
    db.Journal(repeat);
    Check(db.Initialize().Matches.Count == 143, "Journal replay does not duplicate a shared duel");
    q.Prune(stamp - 1);
    q.Flush(errors.Add);
    Check(db.Initialize().Matches.Values.Count(x => x.Legacy == null) == 3, "Queued expiration keeps the exact cutoff");
    File.WriteAllText(legacyPlayers, "{");
    Check(db.Initialize().Players[id].Wins == 7, "Existing database ignores old JSON on restart");
    if (!config.IsSqlite) return;

    var legacyDb = new StorageConfig { Type = "sqlite", SqliteFile = "legacy-v1.db", ImportJson = false, PluginDir = config.PluginDir };
    using (var connection = legacyDb.Create(dir))
    {
        connection.Open();
        foreach (var sql in new[]
        {
            "CREATE TABLE k4_duels_meta (server_id VARCHAR(48) NOT NULL PRIMARY KEY, schema_version INT NOT NULL)",
            "CREATE TABLE k4_duels_players (server_id VARCHAR(48) NOT NULL, steam_id VARCHAR(20) NOT NULL, player_name VARCHAR(128) NOT NULL, wins INT NOT NULL, losses INT NOT NULL, auto_accept INT NOT NULL, remember_choice INT NOT NULL, show_tips INT NOT NULL, arena_name VARCHAR(64), weapon_id INT NOT NULL, kit_id INT NOT NULL, mode_id INT NOT NULL, PRIMARY KEY(server_id,steam_id))",
            "CREATE TABLE k4_duels_history (server_id VARCHAR(48) NOT NULL, steam_id VARCHAR(20) NOT NULL, position_id INT NOT NULL, description VARCHAR(512) NOT NULL, PRIMARY KEY(server_id,steam_id,position_id))",
            "CREATE TABLE k4_duels_arenas (server_id VARCHAR(48) NOT NULL, map_name VARCHAR(191) NOT NULL, position_id INT NOT NULL, arena_name VARCHAR(64) NOT NULL, picture VARCHAR(64), t_x DOUBLE, t_y DOUBLE, t_z DOUBLE, t_pitch DOUBLE, t_yaw DOUBLE, ct_x DOUBLE, ct_y DOUBLE, ct_z DOUBLE, ct_pitch DOUBLE, ct_yaw DOUBLE, PRIMARY KEY(server_id,map_name,position_id), UNIQUE(server_id,map_name,arena_name))",
            "INSERT INTO k4_duels_meta(server_id,schema_version) VALUES('default',1)",
            "INSERT INTO k4_duels_players(server_id,steam_id,player_name,wins,losses,auto_accept,remember_choice,show_tips,arena_name,weapon_id,kit_id,mode_id) VALUES('default','76561198998765432','Old',3,2,1,1,1,NULL,0,0,0)"
        })
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }
    var legacyData = new Database(dir, legacyDb).Initialize();
    Check(legacyData.Players[id].Name == "Old" && legacyData.Players[id].Wins == 3 && legacyData.Players[id].PendingXp == 0 && legacyData.Players[id].HeldXp == 0,
          "Schema version 1 database migrates without losing profiles");
    legacyData.Players[id].PendingXp = 250;
    legacyData.Players[id].HeldXp = 40;
    new Database(dir, legacyDb).Write(legacyData);
    using (var connection = legacyDb.Create(dir))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT schema_version FROM k4_duels_meta WHERE server_id='default'";
        Check(Convert.ToInt32(command.ExecuteScalar()) == 4, "Schema version is updated after migration");
    }
    var upgraded = new Database(dir, legacyDb).Initialize();
    Check(upgraded.Players[id].PendingXp == 250 && upgraded.Players[id].HeldXp == 40, "Pending and held XP are stored after schema upgrade");
    using (var connection = legacyDb.Create(dir))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE k4_duels_meta SET schema_version=2 WHERE server_id='default'";
        command.ExecuteNonQuery();
    }
    var version2 = new Database(dir, legacyDb).Initialize();
    Check(version2.Players[id].PendingXp == 250 && version2.Players[id].HeldXp == 40,
          "Schema version 2 database upgrades to version 4");
    using (var connection = legacyDb.Create(dir))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE k4_duels_meta SET schema_version=1 WHERE server_id='default'";
        command.ExecuteNonQuery();
    }
    Check(new Database(dir, legacyDb).Initialize().Players[id].PendingXp == 250,
          "Repeated schema upgrade after an interruption keeps pending XP");
    using (var connection = legacyDb.Create(dir))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE k4_duels_players DROP COLUMN auto_decline;
            UPDATE k4_duels_meta SET schema_version=3 WHERE server_id='default';
            INSERT INTO k4_duels_history VALUES ('default','76561198998765432',0,'Друг  ·  AWP  ·  Поражение');
            """;
        command.ExecuteNonQuery();
    }
    var v4 = new Database(dir, legacyDb).Initialize();
    Check(v4.Players[id].AlwaysAccept && !v4.Players[id].AlwaysDecline && v4.Players[id].HeldXp == 40 &&
          v4.Matches.Values.Single() is { Name1: "Old", Name2: "Друг", Outcome: -1, Terms.Weapon: 1, Date: "—" } &&
          v4.Matches.Values.Single() == new Database(dir, legacyDb).Initialize().Matches.Values.Single(),
          "Version 3 SQL upgrade preserves preference, held XP and old result exactly once");

    void Sql(string sql)
    {
        using var conn = config.Create(dir);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
    Sql("CREATE TRIGGER reject_test BEFORE INSERT ON k4_duels_arenas BEGIN SELECT RAISE(ABORT, 'test'); END");
    var change = new GameData { Players = { [id] = new Profile { Name = "Later" } }, Maps = { ["de_mirage"] = [court] } };
    Fails<DbException>(() => db.Write(change), "Injected database failure");
    using (var conn = config.Create(dir))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT wins FROM k4_duels_players WHERE server_id='default'";
        Check(Convert.ToInt32(cmd.ExecuteScalar()) == 7 && File.Exists(db.RecoveryPath), "Failed change rolls back the full transaction and preserves batch");
    }
    var wrong = new Database(dir, new StorageConfig { SqliteFile = "other.db", ImportJson = false });
    Fails<InvalidDataException>(() => wrong.Initialize(), "Never replay into another database");
    Sql("DROP TRIGGER reject_test");
    var recovered = db.Initialize();
    Check(recovered.Players[id].Name == "Later" && recovered.Maps["de_mirage"].Single() == court, "Recover after database failure");
    Sql("CREATE TRIGGER reject_test BEFORE INSERT ON k4_duels_arenas BEGIN SELECT RAISE(ABORT, 'test'); END");
    q.Player(id, new Profile { Name = "old" });
    q.Map("de_old", [court]);
    q.Poll(errors.Add);
    q.Player(id, new Profile { Name = "new" });
    q.Flush(errors.Add);
    Check(errors.Count > 0 && File.Exists(db.RecoveryPath), "Clean shutdown with write failure preserves journal");
    Sql("DROP TRIGGER reject_test");
    var after = db.Initialize();
    Check(after.Players[id].Name == "new" && after.Maps["de_old"].Single() == court, "Failed writer merges newer queued data before recovery");
}
