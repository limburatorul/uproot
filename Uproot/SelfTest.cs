using System.IO;
using Microsoft.Win32;
using Uproot.Services;

namespace Uproot;

/// <summary>
/// Uproot.exe --selftest: the logic that decides what runs and what gets removed, checked on this PC with a fake app
/// (an Uninstall entry in HKCU, folders and keys named after it) that is cleaned up afterwards. Exit code = failures.
/// </summary>
public static class SelfTest
{
    private static int _failed;
    private static StreamWriter? _log;

    public static int Run()
    {
        _log = new StreamWriter(Path.Combine(Path.GetTempPath(), "uproot-selftest.txt")) { AutoFlush = true };

        // the text box's own menu takes the app's ContextMenu style, from the real App.xaml resources
        App.StyleTextMenus(System.Windows.Application.Current.Resources);
        Check(System.Windows.Application.Current.Resources.Keys.OfType<Type>().Count(t => t.Name is "EditorContextMenu" or "EditorMenuItem") == 2, "the text box menu is themed");

        // command lines
        Check(Commands.Split("\"C:\\x y\\unins000.exe\" /SILENT") == ("C:\\x y\\unins000.exe", "/SILENT"), "quoted command");
        Check(Commands.Split("MsiExec.exe /X{1}") == ("MsiExec.exe", "/X{1}"), "bare command");
        string sys = Environment.SystemDirectory;
        Check(Commands.Split($"{sys}\\cmd.exe /c echo") == ($"{sys}\\cmd.exe", "/c echo"), "unquoted path that exists");
        Check(Commands.Split("C:\\Program Files\\Gone App\\uninst.exe /S") == ("C:\\Program Files\\Gone App\\uninst.exe", "/S"), "unquoted path with spaces that is gone");

        // broken entries
        var drives = Paths.Drives();
        char missing = "QRSTUVWXYZHIJKLMNOP".First(c => !drives.Contains(c));
        var none = new HashSet<char>();
        string sysExe = Environment.SystemDirectory + "\\cmd.exe";
        Check(Inventory.Diagnose(null, false, null, drives, none) is (Issue.NoUninstaller, _, true), "no uninstaller");
        Check(Inventory.Diagnose($"{missing}:\\Games\\x\\unins000.exe", false, null, drives, none) is (Issue.DriveGone, var t1, true) && t1!.Contains($"drive {missing}:"), "uninstaller on a missing drive");
        Check(Inventory.Diagnose("C:\\Nope\\uninst.exe", false, null, drives, none) is (Issue.FilesGone, _, true), "uninstaller deleted");
        Check(Inventory.Diagnose(sysExe, false, $"{missing}:\\Games\\x", drives, none) is (Issue.DriveGone, _, false), "installed on a missing drive, uninstaller still there");
        Check(Inventory.Diagnose(sysExe, false, "C:\\Nope\\Gone App", drives, none) is (Issue.FilesGone, _, false), "install folder deleted, uninstaller still there");
        Check(Inventory.Diagnose("MsiExec.exe /X{1}", true, null, drives, none) is (Issue.None, _, false), "msiexec is not judged");
        Check(Inventory.Diagnose("\\\\host\\share\\u.exe", false, null, drives, none) is (Issue.None, _, false), "a network path is never touched");
        Check(Inventory.Diagnose($"{missing}:\\x\\u.exe", false, null, drives, new HashSet<char> { missing }) is (Issue.None, _, false), "a network drive is never judged");

        // names and safety
        Check(Leftovers.Clean("Foo Bar 2.1.0 (x64)") == "Foo Bar", "clean name with version and arch");
        Check(Leftovers.Clean("Acme, Inc.") == "Acme", "clean publisher");
        Check(Leftovers.Clean("Fallout 4") == "Fallout 4", "a single number stays");
        Check(Sizes.TooBroad("C:\\") && Sizes.TooBroad(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) && Sizes.TooBroad("C:\\Users"), "shared folders are too broad");
        Check(!Sizes.TooBroad(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Foo")), "an app folder is not");
        Check(Paths.Within("C:\\a\\b", "C:\\a") && !Paths.Within("C:\\ab", "C:\\a"), "within");

        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Check(Leftovers.Shared(win) && Leftovers.Shared(win + "\\System32") && Leftovers.Shared(win.ToUpperInvariant() + "\\SysWOW64\\") && Leftovers.Shared("C:/Program Files/Foo/../../Windows/System32"), "nothing inside Windows is a leftover");
        Check(!Leftovers.Shared(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Foo")), "an app's folder in AppData may be");

        // the only registry keys that may be deleted
        const string u = @"Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var ok in new[] { @"HKEY_CURRENT_USER\Software\Foo", @"HKEY_CURRENT_USER\Software\Google\Foo", $@"HKEY_CURRENT_USER\SOFTWARE\{u}\Foo_is1",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Acme\Foo", $@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\{u}\{{1}}" })
            Check(Leftovers.Removable(ok), $"may be removed: {ok}");
        foreach (var no in new[] { @"HKEY_CURRENT_USER\Software", @"HKEY_CURRENT_USER\Software\Google", @"HKEY_CURRENT_USER\Software\Microsoft", @"HKEY_CURRENT_USER\Software\Microsoft\Office",
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Foo", @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Foo", $@"HKEY_LOCAL_MACHINE\SOFTWARE\{u}",
                     $@"HKEY_LOCAL_MACHINE\SOFTWARE\{u}\Foo\Bar", @"HKEY_LOCAL_MACHINE\SYSTEM\Foo", @"HKEY_CURRENT_USER\Software\Acme\Foo\Bar", "HKEY_CURRENT_USER\\Software\\Foo\" /x", @"HKEY_CURRENT_USER\Software\Foo\" })
            Check(!Leftovers.Removable(no), $"never removed: {no}");

        // every real icon on this PC loads without an exception escaping (1.0.0 died on a Store logo with a broken colour profile)
        try
        {
            var apps = Inventory.Desktop().Concat(Inventory.Store()).ToList();
            int loaded = 0;
            Icons.LoadAll(apps, _ => loaded++, CancellationToken.None);
            Check(loaded > 0, $"icons of this PC's apps load without an exception ({loaded} of {apps.Count}; Windows components and gone files have none)");
        }
        catch (Exception ex) { Check(false, $"icons of this PC's apps load: {ex.GetType().Name} {ex.Message}"); }

        Squeeze();
        FakeApp();
        Task.Run(UpdateDownloads).GetAwaiter().GetResult(); // off the UI thread, like FakeApp's uninstaller
        _log.WriteLine(_failed == 0 ? "ALL OK" : $"{_failed} FAILED");
        _log.Dispose();
        return _failed;
    }

    /// <summary>
    /// A fake app whose uninstaller hands off to a child and exits at once, as NSIS and Inno do: Run must wait for the
    /// child. Then its leftovers: its folders and keys are found, a folder another installed app lives in is not.
    /// </summary>
    private static void FakeApp()
    {
        const string name = "Uproot Selftest Fake";
        string key = $@"{Inventory.UninstallPath}\UprootSelftestFake";
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string folder = Path.Combine(local, "Uproot Selftest Fake");
        string shared = Path.Combine(local, "Uproot Selftest Host");
        string keyHkcu = $@"Software\Uproot Selftest Fake";
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "data.bin"), new string('x', 5000));
            Directory.CreateDirectory(Path.Combine(shared, "Uproot Selftest Fake"));   // inside another (installed) app's folder
            Registry.CurrentUser.CreateSubKey(keyHkcu)!.Dispose();
            // the uninstaller: starts a child that removes the entry 3 s later, and exits immediately
            string cmd = $"{Environment.SystemDirectory}\\cmd.exe /c start \"\" /b cmd.exe /c \"ping -n 4 127.0.0.1 >nul & reg delete HKCU\\{key} /f >nul\"";
            using (var k = Registry.CurrentUser.CreateSubKey(key)!) { k.SetValue("DisplayName", name); k.SetValue("UninstallString", cmd); k.SetValue("InstallLocation", folder); }
            using (var k = Registry.CurrentUser.CreateSubKey($@"{Inventory.UninstallPath}\UprootSelftestHost")!) { k.SetValue("DisplayName", "Uproot Selftest Host"); k.SetValue("UninstallString", "x"); k.SetValue("InstallLocation", shared); }

            var app = Inventory.Desktop().FirstOrDefault(a => a.Name == name);
            Check(app != null && app.InstallLocation == folder && !app.IsBroken, "the fake app is listed");
            if (app == null) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = Task.Run(() => Uninstaller.Run(app, quiet: false, CancellationToken.None)).GetAwaiter().GetResult(); // off the UI thread: its awaits would wait for it
            Check(result.Removed && watch.Elapsed.TotalSeconds >= 2.5, $"waited for the child uninstaller ({watch.Elapsed.TotalSeconds:0.0} s, removed {result.Removed})");

            var remaining = Inventory.Desktop();
            var found = Leftovers.Find(app, remaining);
            foreach (var f in found) _log!.WriteLine($"   leftover: {f.Path} {f.SizeText}");
            Check(found.Any(f => f.IsFolder && f.Path == folder && f.Bytes == 5000), "its folder is found, with its size");
            Check(found.Any(f => !f.IsFolder && f.Path.EndsWith(keyHkcu, StringComparison.OrdinalIgnoreCase)), "its key is found");
            Check(!found.Any(f => f.IsFolder && Paths.Within(f.Path, Environment.SystemDirectory)), "the folder of the Windows tool its uninstaller runs through is not");
            var failed = Leftovers.Remove(found.Where(f => !f.IsFolder));
            using (var gone = Registry.CurrentUser.OpenSubKey(keyHkcu)) Check(failed.Count == 0 && gone == null, "its key is removed");
            Check(!found.Any(f => f.Path.StartsWith(shared, StringComparison.OrdinalIgnoreCase)), "a folder inside another installed app is not");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, false);
            Registry.CurrentUser.DeleteSubKeyTree($@"{Inventory.UninstallPath}\UprootSelftestHost", false);
            Registry.CurrentUser.DeleteSubKeyTree(keyHkcu, false);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            if (Directory.Exists(shared)) Directory.Delete(shared, true);
        }
    }

    /// <summary>GameSqueeze's games, read from a shared folder of our own: nothing without it, odd entries skipped, Shelf's added once.</summary>
    private static void Squeeze()
    {
        string real = Ecosystem.Folder, temp = Path.Combine(Path.GetTempPath(), "uproot-selftest-shared");
        try
        {
            Ecosystem.Folder = temp;
            Directory.CreateDirectory(Path.Combine(temp, "apps"));
            Directory.CreateDirectory(Path.Combine(temp, "data"));
            File.WriteAllText(Path.Combine(temp, "data", "gamesqueeze.games.json"), """
                {"schema":1,"games":[{"path":"C:\\G\\Done","size":9000000000,"onDisk":5000000000,"compressed":true,"estimate":null},
                {"path":"C:\\G\\Could\\","size":9000000000,"onDisk":9000000000,"compressed":false,"estimate":6000000000},
                {"path":"\\\\host\\share\\Game","size":9,"estimate":1},{"path":"C:\\","size":9,"estimate":1},{"path":7},"x",null]}
                """);
            var shelf = new[] { ("Could", @"c:\g\could"), ("Other", @"C:\G\Other") };
            Check(Ecosystem.SqueezeGames(shelf).Count == 0, "no games to compress without GameSqueeze");
            File.WriteAllText(Path.Combine(temp, "apps", "gamesqueeze.json"), new System.Text.Json.Nodes.JsonObject { ["schema"] = 1, ["exe"] = Environment.ProcessPath }.ToJsonString());
            var games = Ecosystem.SqueezeGames(shelf);
            Check(games.SequenceEqual([new(@"C:\G\Done", true, 5000000000, 0), new(@"C:\G\Could", false, 9000000000, 3000000000), new(@"C:\G\Other", false, 0, 0)]),
                $"GameSqueeze's games and Shelf's others, once each: {string.Join("; ", games)}");
        }
        finally
        {
            Ecosystem.Folder = real;
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    private static void UpdateDownloads()
    {        string keep = Updater.Folder;
        Updater.Folder = Path.Combine(Path.GetTempPath(), "upd-selftest-" + Guid.NewGuid().ToString("N"));
        var upBody = new byte[200_000];
        new Random(5).NextBytes(upBody);
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(upBody)).ToLowerInvariant();
        int hits = 0;
        var upProbe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        upProbe.Start(); int upPort = ((System.Net.IPEndPoint)upProbe.LocalEndpoint).Port; upProbe.Stop();
        var upServer = new System.Net.HttpListener();
        upServer.Prefixes.Add($"http://localhost:{upPort}/");
        upServer.Start();
        _ = Task.Run(async () =>
        {
            while (upServer.IsListening)
            {
                var c = await upServer.GetContextAsync();
                Interlocked.Increment(ref hits);
                c.Response.StatusCode = c.Request.Url!.AbsolutePath == "/busy" ? 503 : 200;
                c.Response.ContentLength64 = upBody.Length;
                await c.Response.OutputStream.WriteAsync(upBody);
                c.Response.Close();
            }
        });
        Updater.Release At(int v, string digest, string path = "file") => new(new Version(9, 9, v), $"v9.9.{v}", "", $"http://localhost:{upPort}/{path}", upBody.Length, digest);
        void Fetched(Updater.Release r) => Updater.Fetch(r).GetAwaiter().GetResult();
        bool Fails(Action a) { try { a(); return false; } catch (Exception e) when (e is IOException or System.Net.Http.HttpRequestException or UnauthorizedAccessException) { return true; } }
        try
        {
            var r1 = At(1, sha);
            var both = new[] { Updater.Fetch(r1), Updater.Fetch(r1) };
            Task.WaitAll(both);
            Check(hits == 1, "update: two checks at once download once");
            Check(File.ReadAllBytes(Updater.FileFor(r1)).SequenceEqual(upBody) && !File.Exists(Updater.FileFor(r1) + ".part") && Updater.Waiting == r1, "update: found, downloaded without a question, offered");
            Fetched(r1);
            Check(hits == 1, "update: the next check does not download again");
            Updater.Waiting = null; // as after a restart
            Fetched(r1);
            Check(Updater.Waiting == r1 && hits == 1, "update: after a restart the file on the disk is used");
            Updater.Dismiss(r1);
            Check(Updater.Waiting == r1 && File.Exists(Updater.FileFor(r1)), "update: after Later it stays offered");
            Check(Updater.Dismissed(r1) && !Updater.Dismissed(At(2, r1.Sha256!)), "update: Later folds this version only, a newer one comes back whole");

            var bad = At(2, new string('0', 64));
            Check(Fails(() => Fetched(bad)) && !File.Exists(Updater.FileFor(bad)) && !File.Exists(Updater.FileFor(bad) + ".part") && Updater.Waiting != bad, "update: a wrong checksum is deleted, never offered");
            Check(File.Exists(Updater.FileFor(r1)), "update: a failed newer download keeps the one already offered");

            var r3 = At(3, sha, "busy");
            Check(Fails(() => Fetched(r3)) && !File.Exists(Updater.FileFor(r3)), "update: a failed download leaves nothing");
            r3 = At(3, sha);
            Fetched(r3);
            Check(Updater.Waiting == r3, "update: and is tried again at the next check");
            Check(!File.Exists(Updater.FileFor(r1)), "update: the other version's file is removed");

            using (var held = Updater.Hold(Updater.FileFor(r3), r3))
                Check(Fails(() => File.WriteAllText(Updater.FileFor(r3), "x")) && Fails(() => File.Delete(Updater.FileFor(r3)))
                      && Fails(() => File.Move(Updater.FileFor(r3), Updater.FileFor(r3) + "x")) && Fails(() => Directory.Move(Updater.Folder, Updater.Folder + "x")),
                      "update: while checked and held, nobody can write, delete, rename it or its folder");
            System.Diagnostics.Process child;
            using (var held = Updater.Hold(Updater.FileFor(r3), r3)) // as cmd.exe gets it from InstallAndRestart
                child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 6 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
            Check(Fails(() => File.WriteAllText(Updater.FileFor(r3), "x")), "update: the script's process keeps the file held after we let go");
            child.Kill(); child.WaitForExit();

            var changed = (byte[])upBody.Clone();
            changed[1000] ^= 1;
            File.WriteAllBytes(Updater.FileFor(r3), changed);
            Check(Fails(() => Updater.Hold(Updater.FileFor(r3), r3).Dispose()) && !File.Exists(Updater.FileFor(r3)) && Updater.Waiting == null,
                  "update: a file changed after the download is deleted, not run");
            int before = hits;
            Fetched(r3);
            Check(Updater.Waiting == r3 && hits == before + 1, "update: and downloaded again");
            Check(!Updater.Folder.Contains(@"AppData\Roaming"), "update: the folder is not under Roaming, which Backup Labs saves");
        }
        finally
        {
            upServer.Stop();
            Updater.Waiting = null;
            try { Directory.Delete(Updater.Folder, true); } catch (IOException) { }
            Updater.Folder = keep;
        }
    }

    private static void Check(bool ok, string what)
    {
        _log!.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failed++;
    }
}
