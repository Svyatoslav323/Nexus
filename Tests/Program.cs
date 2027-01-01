using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Nexus;

var root = Directory.CreateTempSubdirectory("nexus-tests-").FullName;
var failed = 0;
var passed = 0;
var skipped = 0;
string Dir(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
void Check(bool condition, string what) { if (!condition) throw new Exception(what); }
async Task Test(string name, Func<Task> body)
{
    try { await body(); passed++; Console.WriteLine("PASS " + name); }
    catch (SkipException ex) { skipped++; Console.WriteLine($"SKIP {name}: {ex.Message}"); }
    catch (Exception ex) { failed++; Console.WriteLine($"FAIL {name}: {ex.Message}"); }
}
async Task<string> G(string repo, params string[] args)
{
    var r = await Git.Run(repo, args);
    if (!r.Ok) throw new Exception($"git {string.Join(' ', args)}: {r.Text}");
    return r.Text.Trim();
}
async Task<string> NewRepo(string name)
{
    var dir = Dir(name);
    await G(dir, "init", "-q", "-b", "main");
    await G(dir, "config", "user.name", "Seed");
    await G(dir, "config", "user.email", "seed@example.com");
    File.WriteAllText(Path.Combine(dir, "a.txt"), "one\n");
    await G(dir, "add", "-A");
    await G(dir, "commit", "-qm", "init");
    return dir;
}

// The tests must never read or write the developer's own git configuration.
var home = Dir("home");
Environment.SetEnvironmentVariable("HOME", home);
Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", home);
Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");

await Test("old database migrates, keeps data, gets a backup and loses orphan rows", async () =>
{
    var dir = Dir("olddb");
    using (var c = new SqliteConnection($"Data Source={dir}/nexus.db;Pooling=False"))
    {
        c.Open();
        using var q = c.CreateCommand();
        q.CommandText = @"CREATE TABLE repos(id INTEGER PRIMARY KEY, name TEXT NOT NULL, path TEXT NOT NULL UNIQUE);
            CREATE TABLE bind(repo INTEGER PRIMARY KEY, login TEXT NOT NULL); CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO repos VALUES(1,'a','/a'); INSERT INTO bind VALUES(1,'alice'); INSERT INTO bind VALUES(2,'ghost'); INSERT INTO settings VALUES('language','en');";
        q.ExecuteNonQuery();
    }
    var db = new Db(dir);
    Check(db.All().Count == 1 && db.Login(1) == "alice" && db.GetSetting("language") == "en", "data lost");
    Check(db.Login(2) == null, "orphan kept");
    Check(Directory.GetFiles(db.BackupDir, "nexus-before-*.db").Length == 1, "no backup");
    new Db(dir);
    Check(Directory.GetFiles(db.BackupDir).Length == 1, "migrated twice");
    await Task.CompletedTask;
});

await Test("removing a repository does not pass its account to the next one", async () =>
{
    var db = new Db(Dir("reuse"));
    db.Add("a", "/a"); var a = db.All()[0].Id;
    db.Bind(a, "alice"); db.SetProfile(a, "Alice", "a@example.com", true); db.SetMeta(a, "g", "t", true);
    db.Remove(a);
    db.Add("b", "/b"); var b = db.All()[0].Id;
    Check(a == b, "test expects SQLite to reuse the id");
    Check(db.Login(b) == null && db.Profile(b).Name == "" && !db.GetMeta(b).Favorite, "stale rows inherited");
    await Task.CompletedTask;
});

await Test("default, personal and system account selection", async () =>
{
    var db = new Db(Dir("select"));
    db.Add("a", "/a"); var id = db.All()[0].Id;
    Check(AccountService.Effective(db, id) == null, "no default");
    db.SetSetting("default_account", "work");
    Check(AccountService.Effective(db, id) == "work", "default ignored");
    db.Bind(id, "home"); Check(AccountService.Effective(db, id) == "home", "own ignored");
    db.Bind(id, ""); Check(AccountService.Effective(db, id) == null, "system ignored");
    db.Bind(id, "home"); AccountService.RemoveFromNexus(db, "home");
    Check(AccountService.Effective(db, id) == "home" && AccountService.Check(db, "home") != null, "removed account silently replaced");
    Check(db.All().Count == 1 && db.GetSetting("default_account") == "work", "other data touched");
    await Task.CompletedTask;
});

await Test("import counts only new rows, rejects program settings, round-trips profiles", async () =>
{
    var source = new Db(Dir("export"));
    var path = Dir("p1");
    source.Add("p1", path); var id = source.All()[0].Id;
    source.Bind(id, "alice"); source.SetProfile(id, "Alice", "a@example.com", true);
    source.SetSetting("git_path", "/tmp/evil"); source.SetSetting("trusted_plugins", "x"); source.SetSetting("language", "en");
    var json = source.ExportJson();
    Check(!json.Contains("evil") && !json.Contains("trusted_plugins"), "unsafe setting exported");
    var target = new Db(Dir("import"));
    Check(target.ImportJson(json).ReposAdded == 1, "first import");
    Check(target.ImportJson(json).ReposAdded == 0, "duplicate counted");
    var copy = target.All()[0];
    Check(target.Login(copy.Id) == "alice" && target.Profile(copy.Id).Email == "a@example.com", "profile lost");
    target.ImportJson("{\"settings\":{\"git_path\":\"/tmp/evil\",\"gh_path\":\"x\",\"default_editor\":\"calc.exe\"}}");
    Check(target.GetSetting("git_path") == "" && target.GetSetting("default_editor") == "", "program path imported");
    await Task.CompletedTask;
});

await Test("a broken import changes nothing", async () =>
{
    var db = new Db(Dir("atomic"));
    var path = JsonSerializer.Serialize(Dir("p2"));
    try { db.ImportJson($"{{\"settings\":{{\"language\":\"en\"}},\"repos\":[{{\"Name\":\"x\",\"Path\":{path}}},42]}}"); Check(false, "accepted"); }
    catch (JsonException) { }
    Check(db.All().Count == 0 && db.GetSetting("language") == "", "partial import");
    await Task.CompletedTask;
});

await Test("identity: local config only, manual edits are never overwritten", async () =>
{
    var repo = await NewRepo("identity");
    var db = new Db(Dir("identity-db"));
    db.Add("i", repo); var id = db.All()[0].Id;
    await G(repo, "config", "--unset", "user.name"); await G(repo, "config", "--unset", "user.email");
    var empty = await IdentityService.Check(db, id, repo, null);
    Check(empty.Blocking.Count == 2, "missing identity not blocked");
    db.SetProfile(id, "Alice", "7+alice@users.noreply.github.com", true);
    await IdentityService.AutoApply(db, id, repo);
    Check((await IdentityService.Local(repo)).Name == "Alice", "not applied");
    Check(!File.Exists(Path.Combine(home, ".gitconfig")), "global config written");
    await G(repo, "config", "user.name", "Manual");
    await IdentityService.AutoApply(db, id, repo);
    Check((await IdentityService.Local(repo)).Name == "Manual", "manual edit overwritten");
    var check = await IdentityService.Check(db, id, repo, "alice");
    Check(check.CanSync && check.Warnings.Count == 1, "difference not reported");
    Check((await IdentityService.Check(db, id, repo, "bob")).Warnings.Any(w => w.Contains("bob")), "foreign email not reported");
});

await Test("status handles renames, spaces, quotes, brackets and Cyrillic", async () =>
{
    var repo = await NewRepo("status");
    File.Move(Path.Combine(repo, "a.txt"), Path.Combine(repo, "нова назва.txt"));
    await G(repo, "add", "-A");
    var untrackedName = OperatingSystem.IsWindows() ? "q-uote [1].txt" : "q\"uote [1].txt";
    File.WriteAllText(Path.Combine(repo, untrackedName), "x");
    var s = await GitStatus.Read(repo);
    var renamed = s.Files.Single(f => f.OrigPath != null);
    Check(renamed.Path == "нова назва.txt" && renamed.OrigPath == "a.txt", "rename");
    Check(s.Files.Any(f => f.Path == untrackedName && f.IsUntracked), "untracked name");
});

await Test("discard backs up new folders and touches only the selected files", async () =>
{
    var repo = await NewRepo("discard");
    File.WriteAllText(Path.Combine(repo, "f1.txt"), "keep\n");
    await G(repo, "add", "-A"); await G(repo, "commit", "-qm", "f1");
    File.WriteAllText(Path.Combine(repo, "f1.txt"), "edited\n");
    File.WriteAllText(Path.Combine(repo, "f[1].txt"), "junk");
    Directory.CreateDirectory(Path.Combine(repo, "newdir"));
    File.WriteAllText(Path.Combine(repo, "newdir", "n.txt"), "precious");
    File.WriteAllText(Path.Combine(repo, "added.txt"), "added"); await G(repo, "add", "added.txt");
    File.Move(Path.Combine(repo, "a.txt"), Path.Combine(repo, "b.txt")); await G(repo, "add", "a.txt", "b.txt");
    var s = await GitStatus.Read(repo);
    var backup = Dir("backup");
    var r = await GitStatus.Discard(repo, s.Files.Where(f => f.Path != "f1.txt").ToArray(), backup);
    Check(r.Ok, r.Text);
    Check(File.ReadAllText(Path.Combine(backup, "newdir", "n.txt")) == "precious", "new folder not backed up");
    Check(File.ReadAllText(Path.Combine(repo, "f1.txt")) == "edited\n", "unselected file changed");
    Check(File.Exists(Path.Combine(repo, "a.txt")) && !File.Exists(Path.Combine(repo, "b.txt")), "rename not undone");
    Check((await GitStatus.Read(repo)).Files.Single().Path == "f1.txt", "something left");
});

await Test("merge conflicts are detected and resolvable", async () =>
{
    var repo = await NewRepo("conflict");
    await G(repo, "switch", "-qc", "other"); File.WriteAllText(Path.Combine(repo, "a.txt"), "theirs\n"); await G(repo, "commit", "-qam", "t");
    await G(repo, "switch", "-q", "main"); File.WriteAllText(Path.Combine(repo, "a.txt"), "ours\n"); await G(repo, "commit", "-qam", "o");
    Check(!(await Git.Run(repo, "merge", "other")).Ok, "merge should fail");
    Check((await GitStatus.Read(repo)).Files.Single().IsConflict, "conflict not detected");
    Check((await Git.Files(repo, "checkout", "--theirs", "--", "a.txt")).Ok, "checkout");
    await Git.Files(repo, "add", "--", "a.txt");
    Check(!(await GitStatus.Read(repo)).Files.Any(f => f.IsConflict), "still conflicted");
});

await Test("git errors, missing programs, timeouts and cancellation are reported", async () =>
{
    Check(!(await Git.Run(Dir("not-a-repo"), "status")).Ok, "error ignored");
    Check(!(await ProcessRunner.Run("no-such-program", Array.Empty<string>())).Ok, "missing program");
    if (OperatingSystem.IsWindows()) return;
    var watch = System.Diagnostics.Stopwatch.StartNew();
    Check(!(await ProcessRunner.Run("sleep", new[] { "30" }, timeout: TimeSpan.FromMilliseconds(300))).Ok, "timeout");
    using var cts = new CancellationTokenSource(300);
    Check(!(await ProcessRunner.Run("sleep", new[] { "30" }, ct: cts.Token)).Ok, "cancel");
    Check(watch.Elapsed < TimeSpan.FromSeconds(10), "process not stopped");
});

await Test("a plugin runs only after it is trusted, and a changed file loses trust", async () =>
{
    if (OperatingSystem.IsWindows())
        throw new SkipException("PluginManager uses the Windows LocalAppData path, which this test cannot safely redirect.");
    var db = new Db(Dir("plugin-db"));
    var dir = PluginManager.PluginsDir;
    Directory.CreateDirectory(dir);
    var file = Path.Combine(dir, "t.json");
    File.WriteAllText(file, "{\"name\":\"T\",\"commands\":[]}");
    var p = PluginManager.LoadAll(db).Single(x => x.Name == "T");
    Check(!p.Enabled, "enabled by default");
    PluginManager.SetEnabled(db, p.Id, true);
    Check(PluginManager.LoadAll(db).Single(x => x.Name == "T").Enabled, "not trusted");
    File.WriteAllText(file, "{\"name\":\"T\",\"commands\":[{\"title\":\"x\",\"executable\":\"x\"}]}");
    Check(!PluginManager.LoadAll(db).Single(x => x.Name == "T").Enabled, "changed file still trusted");
    await Task.CompletedTask;
});

await Test("tabs: open, reorder, cycle, close and restore", async () =>
{
    var w = new Workspace();
    w.Open(Workspace.Repo, 1); w.Open(Workspace.Repo, 2); w.Open(Workspace.Settings);
    w.Open(Workspace.Repo, 1);
    Check(w.Tabs.Count == 3 && w.ActiveKey == "repo:1", "duplicate tab");
    w.Move("settings", "repo:1");
    Check(w.Tabs[0].Key == "settings", "reorder");
    w.Cycle(-1); Check(w.ActiveKey == "settings", "cycle back");
    w.Cycle(-1); Check(w.ActiveKey == "repo:2", "cycle wraps");
    w.Close("repo:2"); Check(w.ActiveKey == "repo:1", "neighbour not activated");
    w.Active!.View = "history"; w.Active.Draft = "half-written message"; w.Open(Workspace.Clone); w.ActiveKey = "repo:1";
    var back = Workspace.Load(w.Save());
    Check(back.ActiveKey == "repo:1" && back.Active!.View == "history" && back.Active.Draft == "half-written message", "state lost");
    Check(back.Find("clone") == null, "clone restored");
    back.Prune(new HashSet<long>());
    Check(back.Tabs.Single().Key == "settings" && back.ActiveKey == "settings", "removed repository still open");
    foreach (var bad in new[] { "", "{", "[1]", "{\"Tabs\":null}", "{\"Tabs\":[null,{\"Kind\":\"x\"}],\"ActiveKey\":\"x\"}" })
        Check(Workspace.Load(bad).Tabs.Count == 0 && Workspace.Load(bad).Active == null, "damaged state: " + bad);
    Check(!new Db(Dir("ws-db")).ExportJson().Contains("workspace"), "drafts exported");
    await Task.CompletedTask;
});

await Test("global search finds branches and commits, treating the query as plain text", async () =>
{
    var repo = await NewRepo("search");
    await G(repo, "switch", "-qc", "feature/login-page");
    File.WriteAllText(Path.Combine(repo, "s.txt"), "x"); await G(repo, "add", "-A"); await G(repo, "commit", "-qm", "Fix [auth] (token) refresh");
    var list = new[] { new Repo(1, "search", repo), new Repo(2, "broken", Dir("no-git")) };
    Check((await SearchService.Find(list, "LOGIN")).Single().Value == "feature/login-page", "branch");
    var commit = (await SearchService.Find(list, "[auth] (tok")).Single();
    Check(commit.IsCommit && commit.Title.Contains("refresh"), "commit by message");
    Check((await SearchService.Find(list, commit.Value[..8])).Any(h => h.Value == commit.Value), "commit by hash");
    Check((await SearchService.Find(list, "--all")).Count == 0 && (await SearchService.Find(list, "x")).Count == 0, "odd queries");
});

if (OperatingSystem.IsWindows()) Console.WriteLine("SKIP account tests: the fake gh is a shell script (run them on Linux).");
else
{
    var bin = Dir("bin");
    var log = Path.Combine(root, "gh.log");
    var gh = Path.Combine(bin, "gh");
    File.WriteAllText(gh, """
#!/bin/sh
echo "$@ | GH_TOKEN=$GH_TOKEN" >> "$GH_LOG"
last=""; for a in "$@"; do last="$a"; done
case "$1 $2" in
  "auth token") case "$last" in alice|bob) echo "token-$last";; *) echo "no account $last" >&2; exit 1;; esac ;;
  "auth status") printf 'github.com\n  Logged in to github.com account alice (keyring)\n  - Active account: false\n  Logged in to github.com account bob (keyring)\n  - Active account: true\n' ;;
  "auth logout") exit 0 ;;
  "api user") echo '{"id":7,"name":"Alice A","email":null}' ;;
  "api user/emails") echo "needs user:email" >&2; exit 1 ;;
  "pr list"|"issue list"|"repo list") echo "$GH_TOKEN" ;;
esac
""".Replace("\r\n", "\n"));
    File.SetUnixFileMode(gh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    Environment.SetEnvironmentVariable("GH_LOG", log);
    Git.GhExe = gh;

    var server = Dir("server");
    foreach (var owner in new[] { "alice", "bob" })
    {
        var seed = await NewRepo("seed-" + owner);
        await G(seed, "clone", "-q", "--bare", seed, Path.Combine(server, owner, "private.git"));
        await G(Path.Combine(server, owner, "private.git"), "config", "http.receivepack", "true");
    }
    using var fake = new FakeGitHub(server);
    Git.GitHubUrl = fake.Url;

    await Test("private clone, commit, push, fetch and pull use the repository's account, in parallel", async () =>
    {
        async Task Cycle(string login)
        {
            var target = Path.Combine(root, "clone-" + login);
            var clone = await Git.Clone(login + "/private", target, login, default);
            Check(clone.Ok, clone.Text);
            await G(target, "config", "user.name", login); await G(target, "config", "user.email", login + "@example.com");
            File.WriteAllText(Path.Combine(target, login + ".txt"), "x"); await G(target, "add", "-A"); await G(target, "commit", "-qm", "work");
            foreach (var cmd in new[] { "push", "fetch", "pull" })
            {
                var r = await Git.Remote(target, login, default, cmd);
                Check(r.Ok, cmd + ": " + r.Text);
            }
            Check(await G(Path.Combine(server, login, "private.git"), "log", "-1", "--format=%an") == login, "push missing");
            Check(!File.ReadAllText(Path.Combine(target, ".git", "config")).Contains("token-"), "token in git config");
        }
        await Task.WhenAll(Cycle("alice"), Cycle("bob"));
        Check(!File.ReadAllText(log).Contains("auth switch"), "active account switched");
    });

    await Test("the wrong account is refused and leaves no partial clone", async () =>
    {
        var target = Path.Combine(root, "denied");
        Check(!(await Git.Clone("alice/private", target, "bob", default)).Ok, "bob read alice's repo");
        Check(!Directory.Exists(target), "partial clone left");
        Check(!(await Git.Clone("alice/private", target, "carol", default)).Ok, "unknown account");
    });

    await Test("git hooks do not receive the token in their environment", async () =>
    {
        var target = Path.Combine(root, "clone-alice");
        var hook = Path.Combine(target, ".git", "hooks", "pre-push");
        var dump = Path.Combine(root, "hook-env");
        File.WriteAllText(hook, $"#!/bin/sh\nenv > '{dump}'\n");
        File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(target, "h.txt"), "x"); await G(target, "add", "-A"); await G(target, "commit", "-qm", "hook");
        var r = await Git.Remote(target, "alice", default, "push");
        Check(r.Ok, r.Text);
        if (!File.Exists(dump)) throw new SkipException("this git does not run hooks");
        Check(!File.ReadAllText(dump).Contains("token-"), "token visible to hook");
    });

    await Test("Pull Requests, Issues and repository lists run with the chosen account's token", async () =>
    {
        foreach (var command in new[] { "pr", "issue", "repo" })
        {
            var r = await Git.Gh("alice", null, default, command, "list");
            Check(r.Ok && r.Text.Trim() == "token-alice", command + " used " + r.Text);
        }
        Check((await Git.AccountStatus()).Active == "bob", "active account parsing");
    });

    await Test("noreply address is offered when the email list is not permitted", async () =>
    {
        var db = new Db(Dir("emails-db"));
        var (ok, value, error) = await IdentityService.Fetch(db, "alice");
        Check(ok, error);
        Check(!value!.Complete && value.Emails.Single() == "7+alice@users.noreply.github.com", "wrong list");
        Check(!db.ExportJson().Contains("noreply"), "cached addresses exported");
    });

    await Test("logout keeps all NEXUS data and no token is stored", async () =>
    {
        var dir = Dir("logout-db");
        var db = new Db(dir);
        db.Add("a", "/a"); db.Bind(db.All()[0].Id, "alice"); db.SetSetting("theme_id", "mine");
        Check((await AccountService.Logout("alice")).Ok, "logout");
        Check(db.All().Count == 1 && db.Login(db.All()[0].Id) == "alice" && db.GetSetting("theme_id") == "mine", "data lost");
        Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(dir, "nexus.db"))).Contains("token-"), "token stored");
    });
}

// ----- Discord Rich Presence -----

await Test("update manifest accepts only the configured public release and newer versions", () =>
{
    const string repo = "Svyatoslav323/Nexus-Releases";
    const string version = "2.0.5";
    const string asset = "NEXUS-Setup-2.0.5.exe";
    const string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    var json = JsonSerializer.Serialize(new
    {
        version,
        releaseUrl = $"https://github.com/{repo}/releases/tag/v{version}",
        assetName = asset,
        downloadUrl = $"https://github.com/{repo}/releases/download/v{version}/{asset}",
        sha256 = sha
    });

    Check(UpdateService.TryValidateManifest(json, repo, "2.0.4", out var update, out var error), error);
    Check(update?.Version == version && update.Sha256 == sha, "new release not returned");
    Check(UpdateService.TryValidateManifest(json, repo, version, out update, out error) && update == null,
        "same version offered as update");

    var wrongRepo = json.Replace(repo, "someone-else/Nexus-Releases", StringComparison.Ordinal);
    Check(!UpdateService.TryValidateManifest(wrongRepo, repo, "2.0.4", out _, out _), "foreign repository accepted");
    var wrongHash = json.Replace(sha, "not-a-sha256", StringComparison.Ordinal);
    Check(!UpdateService.TryValidateManifest(wrongHash, repo, "2.0.4", out _, out _), "invalid SHA256 accepted");
    return Task.CompletedTask;
});

await Test("update installer download checks signature and SHA256", async () =>
{
    const string repo = "Svyatoslav323/Nexus-Releases";
    const string version = "9.8.7";
    const string asset = "NEXUS-Setup-9.8.7.exe";
    var bytes = new byte[] { 0x4D, 0x5A, 0x01, 0x02, 0x03, 0x04 };
    var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    var path = Path.Combine(Dir("update-check"), asset);
    await File.WriteAllBytesAsync(path, bytes);
    var check = await UpdateService.VerifyInstallerFileAsync(path, sha, default);
    Check(check.Ok, check.Error);
    check = await UpdateService.VerifyInstallerFileAsync(path, new string('0', 64), default);
    Check(!check.Ok && check.Error.Contains("SHA256"), "checksum mismatch accepted");

    await File.WriteAllBytesAsync(path, new byte[] { 0x00, 0x01, 0x02 });
    var invalid = await UpdateService.VerifyInstallerFileAsync(path, sha, default);
    Check(!invalid.Ok, "non-PE file accepted");

    var releaseUrl = $"https://github.com/{repo}/releases/tag/v{version}";
    var assetUrl = $"https://github.com/{repo}/releases/download/v{version}/{asset}";
    var info = new UpdateInfo(version, releaseUrl, asset, assetUrl, sha);
    var handler = new StaticHttpHandler(bytes, "https://objects.githubusercontent.com/release/installer");
    using var client = new HttpClient(handler);
    var downloaded = await UpdateService.Download(info, client, repo, default);
    Check(downloaded.Ok, downloaded.Error);
    Check(!handler.HadAuthorization, "download sent an authorization header");
    var downloadedCheck = await UpdateService.VerifyInstallerFileAsync(downloaded.Path, sha, default);
    Check(downloadedCheck.Ok, downloadedCheck.Error);
    File.Delete(downloaded.Path);

    var mismatch = info with { Sha256 = new string('0', 64) };
    downloaded = await UpdateService.Download(mismatch, client, repo, default);
    Check(!downloaded.Ok && downloaded.Error.Contains("SHA256"), "download checksum mismatch accepted");
});

await Test("presence shares nothing until enabled and hides repository and branch by default", () =>
{
    var db = new Db(Dir("presence-db"));
    var context = new PresenceContext(PresenceActivity.Editing, "secret-repo", "secret-branch");
    Check(PresenceBuilder.Build(PresenceOptions.Load(db), context) == null, "published while disabled");
    new PresenceOptions(Enabled: true).Save(db);
    var card = PresenceBuilder.Build(PresenceOptions.Load(db), context)!;
    Check(card.State == null && !card.ToString().Contains("secret"), "leaked: " + card);
    var open = new PresenceOptions(true, HideRepository: false, HideBranch: false);
    Check(PresenceBuilder.Build(open, context)!.State == "secret-repo · secret-branch", "state");
    Check(!PresenceBuilder.Build(open with { HideBranch = true }, context)!.State!.Contains("branch"), "branch shown");
    Check(!PresenceBuilder.Build(open with { HideRepository = true }, context)!.State!.Contains("secret-repo"), "repo shown");
    Check(PresenceBuilder.Build(open with { HideAll = true }, context) == null, "hide all ignored");
    Check(PresenceBuilder.Build(open, context with { Branch = "HEAD (no branch)", Repository = null })!.State == null, "status text as branch");
    Check(PresenceBuilder.Build(open, context with { Participants = 3 })!.State!.EndsWith("3"), "participants");
    Check(PresenceBuilder.Build(open, context with { Repository = new string('я', 300) })!.State!.Length <= 128, "too long");
    db.SetSetting("presence_hide_repo", "0");
    Check(!db.ExportJson().Contains("presence_"), "a backup must not carry consent to share");
    return Task.CompletedTask;
});

await Test("presence connects, updates, reconnects and clears against a fake Discord", async () =>
{
    var unobserved = 0;
    EventHandler<UnobservedTaskExceptionEventArgs> watch = (_, e) => { unobserved++; e.SetObserved(); };
    TaskScheduler.UnobservedTaskException += watch;
    var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    server.Start();
    var port = ((System.Net.IPEndPoint)server.LocalEndpoint).Port;
    var running = false;
    var presence = new DiscordPresence("123", async ct =>
    {
        if (!running) return null;
        var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, port, ct);
        return client.GetStream();
    }, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100));
    var wait = TimeSpan.FromSeconds(5);

    static async Task<(int Op, JsonElement Json)> Receive(Stream s)
    {
        var head = new byte[8];
        await s.ReadExactlyAsync(head);
        var body = new byte[BitConverter.ToInt32(head, 4)];
        await s.ReadExactlyAsync(body);
        return (BitConverter.ToInt32(head, 0), JsonDocument.Parse(body).RootElement.Clone());
    }
    static async Task Send(Stream s, int op, string json)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(json);
        await s.WriteAsync((byte[])[.. BitConverter.GetBytes(op), .. BitConverter.GetBytes(body.Length), .. body]);
    }
    async Task<Stream> Accept()
    {
        var s = (await server.AcceptTcpClientAsync().WaitAsync(wait)).GetStream();
        var hello = await Receive(s).WaitAsync(wait);
        Check(hello.Op == 0 && hello.Json.GetProperty("client_id").GetString() == "123", "handshake");
        await Send(s, 1, "{\"cmd\":\"DISPATCH\",\"evt\":\"READY\",\"data\":{}}");
        return s;
    }
    async Task<JsonElement> Activity(Stream s)
    {
        var message = await Receive(s).WaitAsync(wait);
        Check(message.Op == 1 && message.Json.GetProperty("cmd").GetString() == "SET_ACTIVITY", "expected an activity");
        return message.Json.GetProperty("args").GetProperty("activity");
    }

    // Discord is closed: calls return at once and nothing fails.
    presence.Update(true, new("Editing", "repo-a", "activity_edit"));
    await Task.Delay(250);
    Check(presence.Status == PresenceStatus.Waiting, "status " + presence.Status);

    running = true;
    var first = await Accept();
    var shown = await Activity(first);
    Check(shown.GetProperty("state").GetString() == "repo-a" && shown.GetProperty("timestamps").GetProperty("start").GetInt64() > 0, "first status");

    // Quick changes are merged; only the last one is sent.
    presence.Update(true, new("Changes", "repo-b", "activity_git"));
    presence.Update(true, new("History", null, "activity_git"));
    shown = await Activity(first);
    Check(shown.GetProperty("details").GetString() == "History" && !shown.TryGetProperty("state", out _), "merged update");

    await Send(first, 3, "{}");
    Check((await Receive(first).WaitAsync(wait)).Op == 4, "no pong");

    // Discord restarts: the same status comes back by itself.
    first.Dispose();
    var second = await Accept();
    Check((await Activity(second)).GetProperty("details").GetString() == "History", "not restored");

    presence.Update(true, null);
    Check((await Activity(second)).ValueKind == JsonValueKind.Null, "hide all did not clear");
    presence.Update(true, new("Editing", null, "activity_edit"));
    await Activity(second);
    presence.Update(false, null);
    Check((await Activity(second)).ValueKind == JsonValueKind.Null, "disable did not clear");

    presence.Update(true, new("Editing", null, "activity_edit"));
    var third = await Accept();
    await Activity(third);
    var closing = presence.StopAsync();
    Check((await Activity(third)).ValueKind == JsonValueKind.Null, "close did not clear");
    await closing.WaitAsync(wait);

    server.Stop();
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    TaskScheduler.UnobservedTaskException -= watch;
    Check(unobserved == 0, $"{unobserved} unobserved exceptions would crash NEXUS");
});

await Test("a refused Application ID or no ID stays harmless", async () =>
{
    var none = new DiscordPresence("", _ => throw new Exception("must not connect"));
    none.Update(true, new("x1", null, "activity_view"));
    Check(none.Status == PresenceStatus.NotConfigured, "status");
    await none.StopAsync();

    var broken = new DiscordPresence("1", _ => throw new IOException("boom"), retryFirst: TimeSpan.FromMilliseconds(20), retryMax: TimeSpan.FromMilliseconds(40));
    broken.Update(true, new("x1", null, "activity_view"));
    await Task.Delay(150);
    await broken.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
    Check(broken.Error == "boom", "error not kept");
});

try { Directory.Delete(root, true); } catch { }
Console.WriteLine($"{passed} passed, {failed} failed, {skipped} skipped");
return failed == 0 ? 0 : 1;

sealed class SkipException(string reason) : Exception(reason);

sealed class StaticHttpHandler(byte[] content, string finalUrl) : HttpMessageHandler
{
    public bool HadAuthorization { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HadAuthorization = request.Headers.Authorization != null;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(content),
            RequestMessage = new HttpRequestMessage(request.Method, finalUrl)
        });
    }
}
