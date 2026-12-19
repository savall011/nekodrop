// SPDX-License-Identifier: GPL-2.0-only
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static NekoDrop.AppleIdentity;

namespace NekoDrop;

/// <summary>WirDrop's appleid.exe sign-in, renewal, sign-out and log export.</summary>
internal static partial class AppleIdSession
{
    static string LogFile => Path.Combine(Out, "appleid.log");
    internal static bool HasLog => File.Exists(LogFile);
    static string WirDropDevice => Path.Combine(LocalAppData, "WirDrop", "device.txt");
    static string VirtualStoreAdi => Path.Combine(LocalAppData, "VirtualStore", "ProgramData", "Apple Computer", "iTunes", "adi");
    const string WirDropRegistryKey = @"Software\WirDrop";
    static string StandardExe => Path.Combine(AppContext.BaseDirectory, "appleid", "appleid.exe");
    static string PlusExe => Path.Combine(AppContext.BaseDirectory, "appleid-plus", "appleid-plus.exe");
    internal static bool PlusSelected => Modules.Has(Modules.AppleIdPlus) &&
        System.Windows.Application.Current is App app && app.Settings.AppleIdPlusOn;
    internal static bool PlusActive => PlusSelected && File.Exists(PlusExe);
    static string Exe => PlusSelected ? PlusExe : StandardExe;

    /// <summary>appleid.exe is installed (it needs Rust at build time).</summary>
    internal static bool CanSignIn => File.Exists(Exe);

    /// <summary>True when either nekodrop's Apple ID folder or WirDrop's per-PC device file is on disk.</summary>
    internal static bool HasLocalState => Directory.Exists(Out) || File.Exists(WirDropDevice);

    /// <summary>
    /// Forgets the identity, the sign-in session, and the per-PC Anisette
    /// registration (device.txt, HKCU\Software\WirDrop, and CoreADI's
    /// VirtualStore adi folder) so the next sign-in provisions a fresh device
    /// identity. Keeps %LocalAppData%\WirDrop\icloud so it is not re-downloaded.
    /// </summary>
    internal static void SignOut()
    {
        StopHelpers();
        if (Directory.Exists(Out)) Directory.Delete(Out, true);
        if (File.Exists(WirDropDevice)) File.Delete(WirDropDevice);
        if (Directory.Exists(VirtualStoreAdi)) Directory.Delete(VirtualStoreAdi, true);
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(WirDropRegistryKey, throwOnMissingSubKey: false);
    }

    static void StopHelpers()
    {
        var toolDir = Path.GetDirectoryName(Exe);
        if (string.IsNullOrEmpty(toolDir)) return;
        foreach (var name in new[] { "appleid", "appleid-plus", "appleid-anisette" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    if (p.MainModule?.FileName is { } path && path.StartsWith(toolDir, StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                    }
                }
                catch (Exception) { }
                finally { p.Dispose(); }
            }
        }
    }

    static ProcessStartInfo Info(params string[] args)
    {
        Directory.CreateDirectory(Out);
        var psi = new ProcessStartInfo(Exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(Exe)!,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["APPLEID_OUT"] = Out;
        psi.Environment["APPLEID_LOG"] = LogFile;
        psi.Environment["APPLEID_CC"] = ContactsVcf.CountryCode();
        // Hand-set sign-in headers (Settings → Apple ID → Advanced); unset keeps the defaults.
        var s = App.Instance.Settings;
        if (CleanHeader(s.AppleIdClientInfo) is { } clientInfo) psi.Environment["APPLEID_CLIENT_INFO"] = clientInfo;
        if (CleanHeader(s.AppleIdUserAgent) is { } userAgent) psi.Environment["APPLEID_USER_AGENT"] = userAgent;
        return psi;
    }

    /// <summary>appleid's built-in User-Agent (WirDrop gsa::AGENT), shown in the settings as the default.</summary>
    public const string DefaultUserAgent = "akd/1.0 CFNetwork/3860.100.1 Darwin/25.7.0";
    /// <summary>The newer macOS akd Client Info SideStore users reported working (SideStore#1793); also the last automatic profile.</summary>
    public const string SuggestedClientInfo = "<MacBookPro13,3> <Mac OS X;27.2;26B118> <com.apple.AuthKit/1 (com.apple.akd/1.0)>";

    /// <summary>A header value from the settings: trimmed, one line, at most 256 characters; null if empty or unusable.</summary>
    internal static string? CleanHeader(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v) || v.Length > 256 || v.Any(char.IsControl)) return null;
        return v;
    }

    static void AppendClientLog(string op, int exitCode, string? failure, string stderr)
    {
        try
        {
            Directory.CreateDirectory(Out);
            var sb = new StringBuilder();
            var ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            sb.AppendLine($"[{ts}] [client] {op} exit={exitCode}" + (failure is not null ? $" error={failure}" : " ok"));
            // Which sign-in headers were set by hand, so a log tells defaults from overrides.
            var s = App.Instance.Settings;
            if (CleanHeader(s.AppleIdClientInfo) is { } ci) sb.AppendLine($"[{ts}] [client] custom Client Info: {ci}");
            if (CleanHeader(s.AppleIdUserAgent) is { } ua) sb.AppendLine($"[{ts}] [client] custom User-Agent: {ua}");
            if (!string.IsNullOrWhiteSpace(stderr))
            {
                foreach (var line in stderr.Replace("\r\n", "\n").Split('\n'))
                {
                    if (line.Length > 0) sb.AppendLine($"[{ts}] [stderr] {line}");
                }
            }
            File.AppendAllText(LogFile, sb.ToString(), new UTF8Encoding(false));
        }
        catch (Exception) { }
    }

    /// <summary>Redacts personal identifiers and auth headers before exporting appleid.log (#42).</summary>
    static string RedactLog(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = EmailRegex().Replace(text, "<email>");
        text = UserPathRegex().Replace(text, "$1<user>");
        text = SecretHeaderRegex().Replace(text, "$1<redacted>");
        var user = Environment.UserName;
        if (user.Length >= 2) text = text.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase);
        var pc = Environment.MachineName;
        if (pc.Length >= 2) text = text.Replace(pc, "<pc>", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    /// <summary>Writes a redacted copy of appleid.log to <paramref name="destPath"/>.</summary>
    internal static void ExportLog(string destPath)
    {
        var raw = File.Exists(LogFile) ? File.ReadAllText(LogFile, Encoding.UTF8) : "";
        var redacted = RedactLog(raw);
        File.WriteAllText(destPath, redacted, new UTF8Encoding(false));
    }

    internal readonly record struct SignInResult(string? Failure, bool Pending = false);

    /// <summary>
    /// Signs in (appleid.exe --json). Events go to <paramref name="say"/> as
    /// they come ("status", "need_code", "done", "later", "error");
    /// <paramref name="code"/> is asked for the verification code when Apple
    /// wants one. "later" leaves a saved session for --refresh without a new identity.
    /// </summary>
    internal static async Task<SignInResult> SignIn(string email, string password, Action<JsonObject> say, Func<bool, Task<string?>> code, CancellationToken cancellationToken = default)
    {
        await Writer.WaitAsync(cancellationToken);
        try
        {
            var result = await RunSignIn(email, password, say, code, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // A stale ADI (#244): an adi.pb left by an old iTunes makes Apple answer
            // -22410 within a second, before the password is even checked. Move the
            // old ADI aside (kept, not deleted) and try once more: AOSKit registers
            // this PC again with a fresh one.
            if (result.Failure?.Contains("-22410", StringComparison.Ordinal) == true && MoveStaleAdi() is { } moved)
            {
                say(new JsonObject { ["ev"] = "status", ["msg"] = L.T("aid.adiReset") });
                AppendNote($"-22410 with an ADI older than 10 minutes: moved it to {moved}, trying again");
                result = await RunSignIn(email, password, say, code, cancellationToken);
            }
            return result;
        }
        finally { Writer.Release(); }
    }

    /// <summary>Where Apple's ADI (adi.pb, adi-*.pb) lives: AOSKit's default, shared with iTunes.</summary>
    static string AdiFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Apple Computer", "iTunes", "adi");

    /// <summary>
    /// Moves adi*.pb into a dated backup folder next to them when none was written
    /// in the last 10 minutes (a fresh one is this PC's new registration, not a stale
    /// one). Returns the backup folder, or null when nothing was moved.
    /// </summary>
    internal static string? MoveStaleAdi(string? folder = null)
    {
        try
        {
            var dir = folder ?? AdiFolder;
            if (!Directory.Exists(dir)) return null;
            var files = Directory.GetFiles(dir, "adi*.pb");
            if (files.Length == 0 || files.Any(f => DateTime.UtcNow - File.GetLastWriteTimeUtc(f) < TimeSpan.FromMinutes(10))) return null;
            var backup = Path.Combine(dir, "nekodrop-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(backup);
            foreach (var f in files) File.Move(f, Path.Combine(backup, Path.GetFileName(f)));
            return backup;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppendNote("could not move the old ADI aside: " + e.Message);
            return null;
        }
    }

    /// <summary>--adi-reset-selftest: a fresh ADI stays, an old one moves aside whole.</summary>
    internal static int AdiSelfTest()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nekodrop-adi-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "adi.pb"), "x");
            File.WriteAllText(Path.Combine(dir, "adi-2C7CFB60.pb"), "y");
            if (MoveStaleAdi(dir) is not null) { Console.Error.WriteLine("adi: a fresh ADI was moved"); return 1; }
            foreach (var f in Directory.GetFiles(dir, "adi*.pb")) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-400));
            var moved = MoveStaleAdi(dir);
            if (moved is null || Directory.GetFiles(dir, "adi*.pb").Length != 0 || Directory.GetFiles(moved, "adi*.pb").Length != 2)
            { Console.Error.WriteLine("adi: a stale ADI was not moved aside whole"); return 1; }
            if (MoveStaleAdi(Path.Combine(dir, "missing")) is not null) { Console.Error.WriteLine("adi: a missing folder moved something"); return 1; }
            Console.WriteLine("adi reset self-test passed");
            return 0;
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    static void AppendNote(string text)
    {
        try
        {
            Directory.CreateDirectory(Out);
            var ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            File.AppendAllText(LogFile, $"[{ts}] [client] {text}{Environment.NewLine}", new UTF8Encoding(false));
        }
        catch (Exception) { }
    }

    static async Task<SignInResult> RunSignIn(string email, string password, Action<JsonObject> say, Func<bool, Task<string?>> code, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanSignIn) return new(L.T("aid.noTool"));
        using var p = Process.Start(Info("--json"));
        if (p is null) return new(L.T("aid.noTool"));
        var errTask = p.StandardError.ReadToEndAsync();
        try
        {
            await p.StandardInput.WriteLineAsync(new JsonObject { ["email"] = email, ["password"] = password, ["model"] = "MacBookPro18,3" }.ToJsonString().AsMemory(), cancellationToken);
            await p.StandardInput.FlushAsync(cancellationToken);
            var result = await ReadSignInEvents(p.StandardOutput, p.StandardInput, say, code, cancellationToken);
            if (result is null) return new(L.T("aid.cancelled"));
            await p.WaitForExitAsync(cancellationToken);
            var stderr = (await errTask).Trim();
            cancellationToken.ThrowIfCancellationRequested();
            var completed = CompleteSignIn(email, result.Value, p.ExitCode);
            AppendClientLog("sign-in", p.ExitCode, completed.Failure, stderr);
            return completed;
        }
        finally
        {
            // Disposing Process releases its handle but does not stop the helper.
            if (!p.HasExited)
            {
                try { p.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (p.HasExited) { }
                catch (Win32Exception) when (p.HasExited) { }
                await p.WaitForExitAsync();
            }
            await errTask;
        }
    }

    internal static async Task<SignInResult?> ReadSignInEvents(TextReader output, TextWriter input,
        Action<JsonObject> say, Func<bool, Task<string?>> code, CancellationToken cancellation)
    {
        var result = new SignInResult(L.T("aid.ended"));
        while (await output.ReadLineAsync(cancellation) is { } line)
        {
            cancellation.ThrowIfCancellationRequested();
            JsonObject? e;
            try { e = JsonNode.Parse(line) as JsonObject; } catch (System.Text.Json.JsonException) { continue; }
            if (e is null) continue;
            say(e);
            switch ((string?)e["ev"])
            {
                case "need_code":
                    var typed = await code((bool?)e["sent"] ?? false).WaitAsync(cancellation);
                    if (typed is null) return null;
                    await input.WriteLineAsync(new JsonObject { ["code"] = typed }.ToJsonString().AsMemory(), cancellation);
                    await input.FlushAsync(cancellation);
                    break;
                case "done":
                    result = new(null);
                    break;
                case "later":
                    result = new(null, Pending: true);
                    break;
                case "error":
                    result = new((string?)e["msg"] ?? L.T("aid.ended"));
                    break;
            }
        }
        cancellation.ThrowIfCancellationRequested();
        return result;
    }

    internal static SignInResult CompleteSignIn(string email, SignInResult result, int exitCode)
    {
        if (result.Failure is { } failure)
        {
            // Hand-set headers that don't match each other are refused like ADP (#244): say so first.
            var custom = CleanHeader(App.Instance.Settings.AppleIdClientInfo) is not null || CleanHeader(App.Instance.Settings.AppleIdUserAgent) is not null;
            if (custom && (failure.Contains("-22410", StringComparison.Ordinal) || failure.Contains("401", StringComparison.Ordinal)))
                failure += "\n" + L.T("aid.headersMismatch");
            if (failure.Contains("-22410", StringComparison.Ordinal))
                failure += "\n" + L.T("aid.fidoHint");
            return new(failure);
        }
        if (exitCode != 0 || (!result.Pending && !Present)) return new(L.T("aid.ended"));

        // A fresh session needs these markers for --refresh. A deferred sign-in
        // must not relabel a certificate that still belongs to an earlier account.
        if (!result.Pending || !Present)
        {
            Directory.CreateDirectory(Dir);
            Write("source.txt", "appleid");
            Write("account.txt", email);
        }
        return result;
    }

    /// <summary>appleid.exe --refresh, then --contacts: 0 renewed or nothing to do, 2 signed out, 1 later.</summary>
    internal static async Task<int> Refresh()
    {
        if (!Writer.Wait(0)) return 1;
        try
        {
            if (!CanSignIn || Source != "appleid") return 0;
            using var p = Process.Start(Info("--refresh"));
            if (p is null) return 1;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            p.StandardInput.Close();
            await p.WaitForExitAsync();
            await outTask;
            var stderr = (await errTask).Trim();
            if (stderr.Length > 0 || p.ExitCode != 0) AppendClientLog("refresh", p.ExitCode, null, stderr);
            if (p.ExitCode == 0)
            {
                using var c = Process.Start(Info("--contacts"));
                if (c is not null)
                {
                    var cOutTask = c.StandardOutput.ReadToEndAsync();
                    var cErrTask = c.StandardError.ReadToEndAsync();
                    c.StandardInput.Close();
                    await c.WaitForExitAsync();
                    await cOutTask;
                    var cStderr = (await cErrTask).Trim();
                    if (cStderr.Length > 0 || c.ExitCode != 0) AppendClientLog("contacts", c.ExitCode, null, cStderr);
                }
            }
            return p.ExitCode;
        }
        catch (Exception) { return 1; }
        finally { Writer.Release(); }
    }

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex EmailRegex();
    [GeneratedRegex(@"(?i)([A-Z]:\\Users\\)[^\\\s""]+")]
    private static partial Regex UserPathRegex();
    [GeneratedRegex(@"(?i)((?:X-Apple-GS-Token|X-Apple-I-MD(?:-M|-RINFO)?|X-Apple-Identity-Token|Authorization|security-code|password)\s*[:=]\s*)\S+")]
    private static partial Regex SecretHeaderRegex();

}
