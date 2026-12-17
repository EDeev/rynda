using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;

namespace Rynda.Api.Setup;

public sealed record Ran(int Code, string Out, string Err)
{
    public bool Ok => Code == 0;
    /* Последняя содержательная строка ошибки: её и показывают человеку */
    public string Why => (Err.Length > 0 ? Err : Out).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? Tr($"код {Code}");
}

/* Сервер, на котором идёт установка: команды, пакеты, службы, файлы. Всё выполненное пишется в журнал /var/log/rynda-setup.log -
   без ввода и без паролей (они уходят командам только через ввод) */
[UnsupportedOSPlatform("windows")]
public sealed class Machine
{
    public const string Log = "/var/log/rynda-setup.log";

    public async Task<Ran> RunAsync(string file, string[] args, string? input = null, IReadOnlyDictionary<string, string>? env = null, TimeSpan? timeout = null, Stream? output = null, Stream? source = null)
    {
        var start = new ProcessStartInfo(file, args)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = "/",
        };
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) start.Environment[k] = v;
        start.Environment["LC_ALL"] = "C.UTF-8";
        Ran result;
        try
        {
            using var p = Process.Start(start)!;
            using var limit = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(2));
            var text = output is null ? p.StandardOutput.ReadToEndAsync() : CopyAsync(p.StandardOutput.BaseStream, output);
            var errors = p.StandardError.ReadToEndAsync();
            try
            {
                if (source is not null) await source.CopyToAsync(p.StandardInput.BaseStream, limit.Token);
                if (input is not null) await p.StandardInput.WriteAsync(input.AsMemory(), limit.Token);
                p.StandardInput.Close();
            }
            catch (IOException) { }   // программа закончилась раньше, чем дочитала ввод: причину скажет её ошибка
            try { await p.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                p.Kill(entireProcessTree: true);
                return Logged(file, args, new Ran(124, "", Tr("не ответила вовремя")));
            }
            result = new Ran(p.ExitCode, await text, await errors);
        }
        catch (System.ComponentModel.Win32Exception) { result = new Ran(127, "", Tr($"нет программы {file}")); }
        return Logged(file, args, result);

        static async Task<string> CopyAsync(Stream from, Stream to)
        {
            await from.CopyToAsync(to);
            return "";
        }
    }

    static Ran Logged(string file, string[] args, Ran r)
    {
        try
        {
            if (!File.Exists(Log)) File.Create(Log, 1, FileOptions.None).Dispose();
            File.SetUnixFileMode(Log, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.AppendAllText(Log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {file} {string.Join(' ', args)} = {r.Code}\n{(r.Ok ? "" : r.Err)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return r;
    }

    // ---------- пакеты и службы ----------

    static readonly Dictionary<string, string> Quiet = new() { ["DEBIAN_FRONTEND"] = "noninteractive", ["NEEDRESTART_SUSPEND"] = "1", ["UCF_FORCE_CONFFOLD"] = "1" };

    public async Task<bool> InstalledAsync(string package) =>
        (await RunAsync("dpkg-query", ["-W", "-f", "${Status}", package])).Out.EndsWith("ok installed", StringComparison.Ordinal);

    public async Task<bool> AvailableAsync(string package)
    {
        async Task<bool> Candidate() => (await RunAsync("apt-cache", ["policy", package])).Out is var text && text.Contains("Candidate:", StringComparison.Ordinal) && !text.Contains("Candidate: (none)", StringComparison.Ordinal);
        if (await Candidate()) return true;
        await RunAsync("apt-get", ["update", "-q"], env: Quiet, timeout: TimeSpan.FromMinutes(5));   // на свежем сервере списков пакетов ещё нет
        return await Candidate();
    }

    public Task<Ran> InstallAsync(params string[] packages) =>
        RunAsync("apt-get", ["install", "-y", "-q", "--no-install-recommends", .. packages], env: Quiet, timeout: TimeSpan.FromMinutes(20));

    public Task<Ran> ServiceAsync(params string[] args) => RunAsync("systemctl", args);
    public async Task<bool> ActiveAsync(string unit) => (await ServiceAsync("is-active", "--quiet", unit)).Ok;

    // ---------- файлы ----------

    /* Сначала рядом и сразу с нужными правами, потом на место: полупустого или открытого всем файла не бывает ни на миг */
    public async Task WriteAsync(string path, string text, string owner, string mode)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var f = new FileStream(temp, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
                await f.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
            foreach (var (tool, value) in new[] { ("chown", owner), ("chmod", mode) })
                if (await RunAsync(tool, [value, temp]) is { Ok: false } bad) throw new SetupStopped(Tr($"Файл {path} не записался: {bad.Why}"));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    /* Чужой файл перед заменой сохраняется рядом, один раз */
    public static void KeepOriginal(string path)
    {
        if (File.Exists(path) && !File.Exists(path + ".before-rynda")) File.Copy(path, path + ".before-rynda");
    }

    // ---------- сеть ----------

    public static bool IsBusy(int port) => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);

    /* Адрес, с которого сервер ходит наружу. Пакеты при этом не уходят */
    public static string? OwnAddress()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(IPAddress.Parse("192.0.2.1"), 9);
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch (SocketException) { return null; }
    }

    /* Ответ по адресу; null - не ответил. Перенаправления не нужны: спрашиваем то, что знаем точно */
    public static async Task<(int Status, string Body)?> GetAsync(string url, string? token = null, bool anyCertificate = false, int seconds = 5)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        if (anyCertificate) handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(seconds), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (token is { Length: > 0 }) request.Headers.Authorization = new("Bearer", token);
            using var r = await http.SendAsync(request);
            return ((int)r.StatusCode, await r.Content.ReadAsStringAsync());
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or UriFormatException or InvalidOperationException) { return null; }
    }

    /* Файрвол ufw включён - он закроет новый порт */
    public async Task<bool> UfwActiveAsync() => (await RunAsync("ufw", ["status"])).Out.StartsWith("Status: active", StringComparison.Ordinal);
}
