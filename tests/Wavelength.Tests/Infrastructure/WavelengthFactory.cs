using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Sockets;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Wavelength.Web.Data;

namespace Wavelength.Tests.Infrastructure;

/// <summary>
/// Starts the real ASP.NET MVC 5 app with a fresh SQL Server database, which the app creates and seeds on its
/// first request. One app + database per test class; both are removed on dispose. Two hosts:
/// <list type="bullet">
/// <item><b>iisexpress</b> (default on Windows, no Docker): IIS Express serves Wavelength.Web (build the solution
/// first) and the database is created in LocalDB, (localdb)\MSSQLLocalDB.</item>
/// <item><b>docker</b> (default on macOS/Linux): the app runs in a container built from docker/Dockerfile (Mono + XSP)
/// against the SQL Server from docker-compose.yml on localhost:1433 (docker compose up -d sql).</item>
/// </list>
/// Override with WAVELENGTH_TEST_HOST=iisexpress|docker. WAVELENGTH_TEST_SQL overrides the docker-mode SQL Server.
/// </summary>
public class WavelengthFactory : IAsyncLifetime
{
    /// <summary>Docker image tag for the app under test (WAVELENGTH_TEST_IMAGE keeps parallel runs apart).</summary>
    public static readonly string Image = Environment.GetEnvironmentVariable("WAVELENGTH_TEST_IMAGE") ?? "wavelength-test";
    private static readonly SemaphoreSlim BuildLock = new(1, 1);
    private static bool _built;

    public string DatabaseName { get; } = $"Wavelength_T_{Guid.NewGuid():N}"[..26];
    public string BaseUrl { get; private set; } = "";
    private string _container = "";

    private Process? _iisExpress;
    private string? _iisConfigDirectory;
    private readonly Queue<string> _iisLog = new();
    private readonly object _iisLogLock = new();

    public static readonly bool UseIisExpress =
        (Environment.GetEnvironmentVariable("WAVELENGTH_TEST_HOST") ?? (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "iisexpress" : "docker"))
        .Equals("iisexpress", StringComparison.OrdinalIgnoreCase);

    private const string Sa = "User Id=sa;Password=Wavelength!2026;TrustServerCertificate=True;MultipleActiveResultSets=True";
    private const string LocalDb = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

    /// <summary>Connection string the tests use to check the database.</summary>
    private string HostSql => UseIisExpress
        ? LocalDb + ";Database=" + DatabaseName
        : (Environment.GetEnvironmentVariable("WAVELENGTH_TEST_SQL") ?? "Server=localhost,1433") + ";" + Sa + ";Database=" + DatabaseName;

    /// <summary>Connection string handed to the app (WAVELENGTH_DB, read by AppDbContext).</summary>
    private string AppSql => UseIisExpress
        ? $@"Data Source=(localdb)\MSSQLLocalDB;Initial Catalog={DatabaseName};Integrated Security=True;MultipleActiveResultSets=True"
        : $"Data Source=host.docker.internal,1433;Initial Catalog={DatabaseName};User Id=sa;Password=Wavelength!2026;MultipleActiveResultSets=True";

    public static string RepoRoot
    {
        get
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "Wavelength.sln"))) return d.FullName;
            throw new DirectoryNotFoundException("Wavelength.sln not found above " + AppContext.BaseDirectory);
        }
    }

    private static async Task<string> Docker(string args, int timeoutSec = 900)
    {
        var psi = new ProcessStartInfo("docker", args) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = RepoRoot };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        await p.WaitForExitAsync(cts.Token);
        if (p.ExitCode != 0) throw new InvalidOperationException($"docker {args.Split(' ')[0]} failed: {await stderr}");
        return (await stdout).Trim();
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public async Task InitializeAsync()
    {
        var port = FreePort();
        BaseUrl = $"http://localhost:{port}";
        if (UseIisExpress) StartIisExpress(port);
        else await StartContainer(port);

        // the first request creates and seeds the database
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var until = DateTime.UtcNow.AddMinutes(4);
        while (true)
        {
            if (UseIisExpress && _iisExpress!.HasExited)
            {
                _iisExpress.WaitForExit(); // drain redirected output before reporting startup failure
                throw new InvalidOperationException($"IIS Express exited with code {_iisExpress.ExitCode} on {BaseUrl}:\n{IisLog()}");
            }
            try
            {
                var res = await http.GetAsync(BaseUrl + "/terms");
                if (res.StatusCode == HttpStatusCode.OK) break;
            }
            catch (Exception) when (DateTime.UtcNow < until) { }
            if (DateTime.UtcNow > until)
                throw new TimeoutException("The app did not start: " + (UseIisExpress ? "IIS Express on " + BaseUrl + "\n" + IisLog() : await Docker($"logs --tail 30 {_container}")));
            await Task.Delay(1000);
        }
    }

    private async Task StartContainer(int port)
    {
        await BuildLock.WaitAsync();
        try
        {
            if (!_built) { await Docker($"build -q -t {Image} -f docker/Dockerfile ."); _built = true; }
        }
        finally { BuildLock.Release(); }
        _container = await Docker($"run -d --rm --add-host=host.docker.internal:host-gateway -p {port}:8080 -e \"WAVELENGTH_DB={AppSql}\" {Image}");
    }

    // ---------- IIS Express + LocalDB (Windows, no Docker) ----------

    private static readonly object UploadsLock = new();
    private static bool _uploadsCleanupRegistered;

    private void StartIisExpress(int port)
    {
        var web = Path.Combine(RepoRoot, "Wavelength.Web");
        if (!File.Exists(Path.Combine(web, "bin", "Wavelength.Web.dll")))
            throw new InvalidOperationException("Build the solution first (Visual Studio: Build > Build Solution, or msbuild Wavelength.sln): Wavelength.Web\\bin\\Wavelength.Web.dll is missing.");
        var exe = new[]
        {
            Environment.GetEnvironmentVariable("IISEXPRESS_PATH"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IIS Express", "iisexpress.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "IIS Express", "iisexpress.exe"),
        }.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p))
            ?? throw new FileNotFoundException("iisexpress.exe not found (install Visual Studio's ASP.NET workload or set IISEXPRESS_PATH).");

        RegisterUploadsCleanup(Path.Combine(web, "uploads"));
        var config = CreateIisConfiguration(exe, web, port);
        var psi = new ProcessStartInfo(exe, $"/config:\"{config}\" /site:WavelengthTests /systray:false")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.Environment["WAVELENGTH_DB"] = AppSql; // inherited by the app (AppDbContext.DefaultConnection)
        _iisExpress = Process.Start(psi)!;
        _iisExpress.OutputDataReceived += (_, e) => RecordIisLog(e.Data);
        _iisExpress.ErrorDataReceived += (_, e) => RecordIisLog(e.Data);
        _iisExpress.BeginOutputReadLine();
        _iisExpress.BeginErrorReadLine();
    }

    private string CreateIisConfiguration(string exe, string web, int port)
    {
        // /path generates timestamp-named files in a shared temp directory. Parallel launches can
        // pick the same name and overwrite each other's configuration, so give each fixture its own.
        var templateDirectory = Path.Combine(Path.GetDirectoryName(exe)!, "config", "templates", "PersonalWebServer");
        var config = XDocument.Load(Path.Combine(templateDirectory, "applicationhost.config"));
        var appHost = config.Root!.Element("system.applicationHost")!;
        foreach (var pool in appHost.Element("applicationPools")!.Elements("add"))
            pool.SetAttributeValue("CLRConfigFile", Path.Combine(templateDirectory, "aspnet.config"));
        var site = appHost.Element("sites")!.Element("site")!;
        site.SetAttributeValue("name", "WavelengthTests");
        site.Element("application")!.Element("virtualDirectory")!.SetAttributeValue("physicalPath", web);
        site.Element("bindings")!.Element("binding")!.SetAttributeValue("bindingInformation", $":{port}:localhost");

        _iisConfigDirectory = Path.Combine(Path.GetTempPath(), "wavelength-tests", DatabaseName);
        Directory.CreateDirectory(_iisConfigDirectory);
        var path = Path.Combine(_iisConfigDirectory, "applicationhost.config");
        config.Save(path);
        return path;
    }

    private void RecordIisLog(string? line)
    {
        if (line == null) return;
        lock (_iisLogLock)
        {
            _iisLog.Enqueue(line);
            while (_iisLog.Count > 40) _iisLog.Dequeue();
        }
    }

    private string IisLog()
    {
        lock (_iisLogLock) return string.Join(Environment.NewLine, _iisLog);
    }

    /// <summary>Files the tests upload land in Wavelength.Web\\uploads; they are deleted when the test run ends.</summary>
    private static void RegisterUploadsCleanup(string dir)
    {
        lock (UploadsLock)
        {
            if (_uploadsCleanupRegistered) return;
            _uploadsCleanupRegistered = true;
            var before = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToHashSet() : new HashSet<string>();
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                if (!Directory.Exists(dir)) return;
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    if (!before.Contains(f)) try { File.Delete(f); } catch { /* best effort */ }
            };
        }
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        if (_container != "") try { await Docker($"rm -f {_container}", 60); } catch { /* already gone */ }
        if (_iisExpress != null)
        {
            try
            {
                if (!_iisExpress.HasExited) _iisExpress.Kill(true);
                await _iisExpress.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch { /* best effort */ }
            finally { _iisExpress.Dispose(); }
        }
        if (_iisConfigDirectory != null)
        {
            try
            {
                File.Delete(Path.Combine(_iisConfigDirectory, "applicationhost.config"));
                Directory.Delete(_iisConfigDirectory);
            }
            catch { /* best effort */ }
        }
        try
        {
            await using var db = NewDb();
            await db.Database.ExecuteSqlAsync($"""
                DECLARE @databaseName sysname = {DatabaseName};
                IF DB_ID(@databaseName) IS NOT NULL
                BEGIN
                    DECLARE @quotedName nvarchar(258) = QUOTENAME(@databaseName);
                    DECLARE @statement nvarchar(max) =
                        N'ALTER DATABASE ' + @quotedName + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; '
                        + N'DROP DATABASE ' + @quotedName + N';';
                    EXEC sys.sp_executesql @statement;
                END;
                """);
        }
        catch { /* best effort */ }
    }

    public Session NewSession() => new(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true, CookieContainer = new CookieContainer() })
    {
        BaseAddress = new Uri(BaseUrl),
        Timeout = TimeSpan.FromSeconds(120),
    });

    public async Task<Session> LoginAs(string email, string password = Seeder.DemoPassword)
    {
        var s = NewSession();
        await s.Login(email, password);
        return s;
    }

    /// <summary>A database context for test-side checks (same tables as the app, mapped with EF Core).</summary>
    public AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(HostSql.Replace(";Database=" + DatabaseName, ";Database=master")).UseSnakeCaseNamingConvention().Options);

    public async Task<T> Db<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(HostSql).UseSnakeCaseNamingConvention().Options);
        return await work(db);
    }

    public Task Db(Func<AppDbContext, Task> work) => Db(async db => { await work(db); return 0; });

    /// <summary>Whether a file (e.g. an uploaded "/uploads/..." url) is served by the app.</summary>
    public async Task<bool> FileExists(string url)
    {
        using var http = new HttpClient();
        var res = await http.GetAsync(BaseUrl + url);
        return res.StatusCode == HttpStatusCode.OK;
    }
}

/// <summary>Demo password of the seeded accounts (WavelengthInitializer.DemoPassword in the app).</summary>
public static class Seeder
{
    public const string DemoPassword = "Wavelength123!";
}
