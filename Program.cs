using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using QibixxMdbCashless;

var builder = WebApplication.CreateBuilder(args);
var settings = ApiSettings.Load(builder.Configuration, builder.Environment.IsDevelopment());

builder.WebHost.UseUrls(settings.ListenUrl);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<QibixxCreditGateway>();
builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredService<QibixxCreditGateway>());
builder.Services.AddSingleton<CreditSender>();

var app = builder.Build();

app.MapGet("/", () => Results.Ok(new { status = "running", health = "/health", endpoint = "/api/credits" }));
app.MapGet("/health", () => Results.Ok(new { status = "running" }));
app.MapPost("/api/credits", async (
    HttpContext http,
    [FromBody] CreditRequest request,
    ApiSettings config,
    CreditSender sender,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    if (!BasicAuth.IsValid(http.Request.Headers["Authorization"].ToString(), config.Username, config.Password))
    {
        http.Response.Headers["WWW-Authenticate"] = "Basic realm=\"VendingLocalApi\", charset=\"UTF-8\"";
        return Results.Unauthorized();
    }

    var bank = (request.EffectiveBank ?? "").Trim().ToUpperInvariant();
    var user = (request.User ?? "").Trim();
    if (string.IsNullOrWhiteSpace(bank) || bank.Length > 20)
        return Results.BadRequest(new { error = "bank es obligatorio y debe tener máximo 20 caracteres." });
    if (string.IsNullOrWhiteSpace(user) || user.Length > 100)
        return Results.BadRequest(new { error = "user es obligatorio y debe tener máximo 100 caracteres." });
    if (request.Amount <= 0 || request.Amount > config.MaxCreditAmount ||
        decimal.Round(request.Amount, 2, MidpointRounding.AwayFromZero) != request.Amount)
        return Results.BadRequest(new { error = $"amount debe ser mayor que cero, tener como máximo dos decimales y no superar {config.MaxCreditAmount}." });

    var headerKey = http.Request.Headers["Idempotency-Key"].ToString().Trim();
    var bodyKey = (request.TransactionId ?? "").Trim();
    if (headerKey.Length > 0 && bodyKey.Length > 0 && !string.Equals(headerKey, bodyKey, StringComparison.Ordinal))
        return Results.BadRequest(new { error = "Idempotency-Key y transactionId deben coincidir si ambos se envían." });
    var transactionId = headerKey.Length > 0 ? headerKey : bodyKey;
    if (transactionId.Length == 0)
        transactionId = Guid.NewGuid().ToString("N");
    if (transactionId.Length > 128 || transactionId.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_' and not '.' and not ':'))
        return Results.BadRequest(new { error = "Idempotency-Key debe tener hasta 128 caracteres alfanuméricos o . _ : -." });

    try
    {
        var result = await sender.SendAsync(transactionId, bank, user, request.Amount, cancellationToken);
        if (result.Status == "OK")
        {
            logger.LogInformation("Sesión Qibixx {TransactionId}: {Bank}, {User}, monto {Amount}, duplicada={Duplicate}.",
                transactionId, bank, user, request.Amount, result.Duplicate);
            return Results.Ok(new
            {
                transactionId,
                status = "OK",
                simulated = config.SimulationMode,
                duplicate = result.Duplicate,
                bank,
                user,
                amount = request.Amount,
                sessionStarted = !config.SimulationMode
            });
        }

        if (result.Status == "PENDIENTE")
            return Results.Json(new { transactionId, status = result.Status, error = result.Detail }, statusCode: 409);

        logger.LogError("Transacción Qibixx {TransactionId} fallida: {Error}", transactionId, result.Detail);
        return Results.Json(new { transactionId, status = "ERROR", error = result.Detail }, statusCode: 502);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Error enviando crédito Qibixx para {TransactionId}.", transactionId);
        return Results.Json(new { transactionId, status = "ERROR", error = ex.GetBaseException().Message }, statusCode: 500);
    }
});

app.Run();

public partial class Program { }

sealed class CreditRequest
{
    public string Bank { get; init; } = "";
    public string Application { get; init; } = "";
    public string User { get; init; } = "";
    public decimal Amount { get; init; }
    public string TransactionId { get; init; } = "";
    public string EffectiveBank => string.IsNullOrWhiteSpace(Bank) ? Application : Bank;
}

sealed class ApiSettings
{
    public required string ListenUrl { get; init; }
    public required string Username { get; init; }
    public required string Password { get; init; }
    public required string LogPath { get; init; }
    public required string QibixxPortName { get; init; }
    public required string QibixxAddress { get; init; }
    public bool SimulationMode { get; init; }
    public decimal MaxCreditAmount { get; init; }

    public static ApiSettings Load(IConfiguration configuration, bool isDevelopment)
    {
        var username = configuration["LocalApi:Username"] ?? "";
        var password = configuration["LocalApi:Password"] ?? "";
        if (isDevelopment)
        {
            if (string.IsNullOrWhiteSpace(username)) username = "vending-reader";
            if (string.IsNullOrWhiteSpace(password) || password.StartsWith("CHANGE_ME", StringComparison.OrdinalIgnoreCase))
                password = "dev-only-vending-password";
        }
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password) ||
            password.StartsWith("CHANGE_ME", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Configura LocalApi:Username y LocalApi:Password en appsettings.json o variables de entorno.");

        return new ApiSettings
        {
            ListenUrl = configuration["LocalApi:ListenUrl"] ?? "http://127.0.0.1:5098",
            Username = username,
            Password = password,
            LogPath = configuration["LocalApi:CreditLogPath"] ?? Path.Combine(AppContext.BaseDirectory, "credits.log"),
            QibixxPortName = configuration["Qibixx:PortName"] ?? "COM3",
            QibixxAddress = configuration["Qibixx:Address"] ?? "0x10",
            SimulationMode = bool.TryParse(configuration["Qibixx:SimulationMode"], out var simulation) && simulation,
            MaxCreditAmount = decimal.TryParse(configuration["LocalApi:MaxCreditAmount"], NumberStyles.Number, CultureInfo.InvariantCulture, out var max) && max > 0 ? max : 500m
        };
    }
}

sealed class QibixxCreditGateway : IHostedService, IAsyncDisposable
{
    private readonly ApiSettings _settings;
    private readonly ILogger<QibixxCreditGateway> _logger;
    private QibixxMdbCashlessDevice? _device;
    private AutomaticCreditController? _controller;

    public QibixxCreditGateway(ApiSettings settings, ILogger<QibixxCreditGateway> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_settings.SimulationMode)
        {
            _logger.LogWarning("Qibixx está en modo simulado; no se abrirá ningún COM ni se enviará crédito físico.");
            return;
        }

        _device = new QibixxMdbCashlessDevice(_settings.QibixxPortName);
        _device.MessageReceived += line => _logger.LogInformation("QIBIXX > {Message}", line);
        _device.Diagnostic += message => _logger.LogWarning("Qibixx: {Message}", message);
        await _device.ConnectAsync(cancellationToken);
        await _device.InitializeCashlessAsync(new CashlessConfiguration(Address: _settings.QibixxAddress), cancellationToken);
        _controller = new AutomaticCreditController(_device);
        _controller.Diagnostic += message => _logger.LogInformation("Qibixx sesión: {Message}", message);
        _logger.LogInformation("Qibixx conectado en {Port}; cashless habilitado en {Address}.", _settings.QibixxPortName, _settings.QibixxAddress);
    }

    public async Task<string> SendCreditAsync(decimal amount, CancellationToken cancellationToken)
    {
        if (_settings.SimulationMode)
            return "SIMULATED";
        if (_controller is null)
            throw new InvalidOperationException("El servicio Qibixx no quedó inicializado.");
        return await _controller.SendPaidCreditAsync(amount, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_controller is not null)
            await _controller.DisposeAsync();
        if (_device is not null)
            await _device.DisposeAsync();
    }
}

sealed class CreditSender(ApiSettings settings, QibixxCreditGateway gateway)
{
    private static readonly SemaphoreSlim TransactionLock = new(1, 1);

    public async Task<CreditTransactionResult> SendAsync(string transactionId, string bank, string user, decimal amount, CancellationToken cancellationToken)
    {
        await TransactionLock.WaitAsync(cancellationToken);
        try
        {
            var entries = await ReadLogAsync();
            var existing = entries.LastOrDefault(x => x.TransactionId == transactionId);
            if (existing is not null)
                return new CreditTransactionResult(existing.Status, existing.Detail, true);

            var now = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
            var pending = new CreditLogEntry(transactionId, now, Clean(bank), Clean(user), amount.ToString("0.##", CultureInfo.InvariantCulture),
                "PENDIENTE", now, "Solicitud registrada; envío Qibixx pendiente.");
            entries.Add(pending);
            await WriteLogAsync(entries);

            CreditLogEntry finished;
            try
            {
                var response = await gateway.SendCreditAsync(amount, cancellationToken);
                finished = pending with
                {
                    Status = "OK",
                    UpdatedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture),
                    Detail = settings.SimulationMode ? "Modo simulado; no se envió crédito físico." : $"Sesión cashless iniciada y confirmada por Qibixx: {Clean(response)}"
                };
            }
            catch (Exception ex)
            {
                finished = pending with
                {
                    Status = "ERROR",
                    UpdatedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture),
                    Detail = Clean(ex.GetBaseException().Message)
                };
            }

            entries[^1] = finished;
            await WriteLogAsync(entries);
            return new CreditTransactionResult(finished.Status, finished.Detail, false);
        }
        finally { TransactionLock.Release(); }
    }

    private async Task<List<CreditLogEntry>> ReadLogAsync()
    {
        var path = Path.GetFullPath(settings.LogPath);
        if (!File.Exists(path)) return new List<CreditLogEntry>();
        var result = new List<CreditLogEntry>();
        foreach (var line in await File.ReadAllLinesAsync(path))
        {
            var entry = CreditLogEntry.Parse(line);
            if (entry is not null) result.Add(entry);
        }
        return result;
    }

    private async Task WriteLogAsync(List<CreditLogEntry> entries)
    {
        var path = Path.GetFullPath(settings.LogPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        await File.WriteAllLinesAsync(temp, entries.Select(x => x.ToLogLine()), Encoding.UTF8);
        File.Move(temp, path, true);
    }

    private static string Clean(string value) => value.Replace("|", "/").Replace("\r", " ").Replace("\n", " ").Trim();
}

sealed record CreditTransactionResult(string Status, string Detail, bool Duplicate);
sealed record CreditLogEntry(string TransactionId, string TransactionTime, string Bank, string User, string Amount,
    string Status, string UpdatedAt, string Detail)
{
    public string ToLogLine() => string.Join('|', TransactionId, TransactionTime, Bank, User, Amount, Status, UpdatedAt, Detail);
    public static CreditLogEntry? Parse(string line)
    {
        var fields = line.Split('|', 8);
        return fields.Length == 8 ? new(fields[0], fields[1], fields[2], fields[3], fields[4], fields[5], fields[6], fields[7]) : null;
    }
}

static class BasicAuth
{
    public static bool IsValid(string header, string configuredUser, string configuredPassword)
    {
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
            var separator = decoded.IndexOf(':');
            if (separator <= 0) return false;
            return Equal(decoded[..separator], configuredUser) && Equal(decoded[(separator + 1)..], configuredPassword);
        }
        catch (FormatException) { return false; }
    }
    private static bool Equal(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
