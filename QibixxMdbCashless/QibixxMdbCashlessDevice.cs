using System.Globalization;
using System.IO.Ports;

namespace QibixxMdbCashless;

public sealed record VendRequest(decimal Amount, int? ProductId, string RawMessage);
public sealed record CashlessConfiguration(
    string CurrencyCode = "0x1068",
    int DecimalPlaces = 2,
    int ScaleFactor = 1,
    string Address = "0x10",
    bool AlwaysIdle = true);

/// <summary>
/// Host-side client for Qibixx MDB-USB's ASCII API, operating as an MDB cashless peripheral.
/// MDB bus timing/protocol is handled by the Qibixx firmware; this class sends its documented
/// high-level commands over the USB virtual COM port.
/// </summary>
public sealed class QibixxMdbCashlessDevice : IQibixxCashlessDevice, IAsyncDisposable
{
    private readonly SerialPort _port;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _stateLock = new();
    private CancellationTokenSource? _readerCts;
    private Task? _readerTask;
    private TaskCompletionSource<string>? _enableWaiter;
    private TaskCompletionSource<string>? _creditWaiter;
    private TaskCompletionSource<string>? _commandWaiter;
    private Func<string, bool>? _commandMatcher;
    private decimal? _creditBeingStarted;
    private decimal? _pendingVendAmount;
    private bool _vendDecisionSent;
    private bool _cashlessEnabled;
    private bool _sessionActive;
    private bool _stateUncertain;
    private volatile bool _connectionFaulted;

    public event Action<string>? MessageReceived;
    public event Action<string>? Diagnostic;
    public event Action<VendRequest>? VendRequested;
    public event Action<string>? VendFinished;

    public string PortName => _port.PortName;
    public bool IsConnected => _port.IsOpen && !_connectionFaulted;

    public bool IsCashlessEnabled
    {
        get { lock (_stateLock) return _cashlessEnabled; }
    }

    public bool IsVendPending
    {
        get { lock (_stateLock) return _pendingVendAmount is not null; }
    }

    public bool IsSessionActive
    {
        get { lock (_stateLock) return _sessionActive; }
    }

    public QibixxMdbCashlessDevice(string portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
            throw new ArgumentException("Indica el puerto COM del Qibixx, por ejemplo COM4.", nameof(portName));

        _port = new SerialPort(portName, 115200, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            NewLine = "\n",
            ReadTimeout = 300,
            WriteTimeout = 2000
        };
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_port.IsOpen)
            throw new InvalidOperationException("El puerto ya está abierto.");

        _port.Open();
        _connectionFaulted = false;
        _readerCts = new CancellationTokenSource();
        _readerTask = Task.Run(() => ReadLoop(_readerCts.Token), CancellationToken.None);

        // La consulta de versión confirma el enlace USB/COM. La respuesta llega como v,...
        await Task.Delay(100, cancellationToken);
        await SendCommandAsync("V", cancellationToken);
    }

    /// <summary>Activa el periférico cashless. Espera a que la vending informe ENABLED.</summary>
    public async Task EnableCashlessAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        TaskCompletionSource<string> waiter;
        lock (_stateLock)
        {
            if (_cashlessEnabled)
                return;

            waiter = NewWaiter();
            _enableWaiter = waiter;
        }

        try
        {
            await SendCommandAsync("C,1", cancellationToken);
            var response = await waiter.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(20), cancellationToken);
            if (response.StartsWith("c,ERR", StringComparison.OrdinalIgnoreCase) &&
                !response.Contains("cashless is on", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Qibixx rechazó la activación: {response}");
            if (!IsCashlessEnabled)
                throw new InvalidOperationException($"No se confirmó el estado ENABLED de la vending: {response}");
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_enableWaiter, waiter))
                    _enableWaiter = null;
            }
        }
    }

    /// <summary>
    /// Reaplica los parámetros volátiles del Cashless Slave y lo habilita. Debe llamarse al
    /// arrancar la aplicación, usando una dirección confirmada para esta máquina.
    /// </summary>
    public async Task InitializeCashlessAsync(
        CashlessConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ValidateConfiguration(configuration);

        // C,0 is a control command; the device does not guarantee a synchronous
        // STATUS response to it. Wait for that response here caused a false timeout
        // before the first SETCONF command. Any actual configuration rejection is
        // reported by the c,SET,OK / c,ERR response checked below.
        await SendCommandAsync("C,0", cancellationToken);
        await Task.Delay(300, cancellationToken);

        var parameters = new[]
        {
            $"mdb-currency-code={configuration.CurrencyCode}",
            $"mdb-decimal-places={configuration.DecimalPlaces}",
            $"mdb-scale-factor={configuration.ScaleFactor}",
            $"mdb-address={configuration.Address}",
            $"mdb-always-idle={(configuration.AlwaysIdle ? 1 : 0)}"
        };

        foreach (var parameter in parameters)
        {
            var response = await SendAndWaitAsync(
                $"C,SETCONF,{parameter}",
                line => line.Equals("c,SET,OK", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("c,ERR", StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(5), cancellationToken);

            if (!response.Equals("c,SET,OK", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Qibixx rechazó la configuración '{parameter}': {response}");
        }

        await EnableCashlessAsync(cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Inicia una sesión cashless con fondos ya cobrados. El monto debe estar expresado en la
    /// moneda/escala configurada para la vending. No reintentes automáticamente ante timeout:
    /// el comando pudo haber sido aceptado aunque la respuesta no llegara al PC.
    /// </summary>
    public async Task<string> StartCreditSessionAsync(
        decimal amount,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        ValidateAmount(amount);

        TaskCompletionSource<string> waiter;
        lock (_stateLock)
        {
            if (!_cashlessEnabled)
                throw new InvalidOperationException("La vending aún no reporta c,STATUS,ENABLED.");
            if (_stateUncertain)
                throw new InvalidOperationException("El estado MDB quedó incierto tras un timeout. Verifica la máquina antes de reiniciar o enviar otro crédito.");
            if (_sessionActive || _creditWaiter is not null)
                throw new InvalidOperationException("Ya hay una sesión cashless activa o en curso.");

            waiter = NewWaiter();
            _creditWaiter = waiter;
            _creditBeingStarted = amount;
        }

        var commandSent = false;
        try
        {
            await SendCommandAsync($"C,START,{FormatAmount(amount)}", cancellationToken);
            commandSent = true;
            var response = await waiter.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10), cancellationToken);

            if (response.StartsWith("c,ERR", StringComparison.OrdinalIgnoreCase))
            {
                lock (_stateLock)
                    _creditBeingStarted = null;
                throw new InvalidOperationException($"La vending/Qibixx rechazó el inicio del crédito: {response}");
            }

            return response;
        }
        catch (TimeoutException)
        {
            lock (_stateLock)
                _stateUncertain = true;
            throw new TimeoutException("No llegó confirmación del inicio de sesión. Puede que la vending haya recibido el crédito; verifica la pantalla antes de intentar otra vez.");
        }
        catch (OperationCanceledException) when (commandSent)
        {
            lock (_stateLock)
                _stateUncertain = true;
            throw new OperationCanceledException("Se canceló la espera después de enviar el crédito. Verifica la vending antes de reintentar.", cancellationToken);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_creditWaiter, waiter))
                    _creditWaiter = null;
            }
        }
    }

    /// <summary>Autoriza el importe exacto que la vending pidió en c,STATUS,VEND,...</summary>
    public async Task ApproveCurrentVendAsync(CancellationToken cancellationToken = default)
    {
        decimal amount;
        lock (_stateLock)
        {
            amount = _pendingVendAmount ?? throw new InvalidOperationException("No hay una solicitud VEND pendiente.");
            if (_vendDecisionSent)
                throw new InvalidOperationException("La solicitud VEND actual ya fue respondida.");
            _vendDecisionSent = true;
        }

        try
        {
            await SendCommandAsync($"C,VEND,{FormatAmount(amount)}", cancellationToken);
            lock (_stateLock)
                _pendingVendAmount = null;
        }
        catch
        {
            lock (_stateLock)
                _vendDecisionSent = false;
            throw;
        }
    }

    /// <summary>Rechaza la solicitud VEND actual según la API Cashless Slave de Qibixx.</summary>
    public async Task DenyCurrentVendAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_pendingVendAmount is null)
                throw new InvalidOperationException("No hay una solicitud VEND pendiente.");
            if (_vendDecisionSent)
                throw new InvalidOperationException("La solicitud VEND actual ya fue respondida.");
            _vendDecisionSent = true;
        }

        try
        {
            await SendCommandAsync("C,VEND,-1", cancellationToken);
            lock (_stateLock)
                _pendingVendAmount = null;
        }
        catch
        {
            lock (_stateLock)
                _vendDecisionSent = false;
            throw;
        }
    }

    /// <summary>Rechaza una solicitud VEND que aún no haya sido respondida.</summary>
    public async Task CancelPendingVendAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_pendingVendAmount is null)
                return;
            if (_vendDecisionSent)
                throw new InvalidOperationException("La solicitud VEND ya está siendo respondida y no se puede reemplazar ahora.");
        }

        await DenyCurrentVendAsync(cancellationToken);
    }

    /// <summary>
    /// Autoriza la selección solo si cabe dentro del saldo pagado que administra la aplicación;
    /// si no alcanza, rechaza la solicitud. La aplicación descuenta el precio al recibir
    /// c,VEND,SUCCESS, no al enviar la autorización.
    /// </summary>
    public async Task<bool> AuthorizeCurrentVendAsync(
        decimal availablePaidBalance,
        CancellationToken cancellationToken = default)
    {
        if (availablePaidBalance < 0 || decimal.Round(availablePaidBalance, 2) != availablePaidBalance)
            throw new ArgumentOutOfRangeException(nameof(availablePaidBalance), "El saldo debe ser no negativo y tener como máximo dos decimales.");

        decimal requestedAmount;
        lock (_stateLock)
        {
            requestedAmount = _pendingVendAmount ?? throw new InvalidOperationException("No hay una solicitud VEND pendiente.");
        }

        if (requestedAmount <= availablePaidBalance)
        {
            await ApproveCurrentVendAsync(cancellationToken);
            return true;
        }

        await DenyCurrentVendAsync(cancellationToken);
        return false;
    }

    /// <summary>Cancela una sesión Authorization-First que todavía no llegó a una solicitud VEND.</summary>
    public async Task StopSessionAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_pendingVendAmount is not null)
                throw new InvalidOperationException("Hay una venta pendiente; respóndela con ApproveCurrentVendAsync o DenyCurrentVendAsync.");
        }

        await SendCommandAsync("C,STOP", cancellationToken);
        lock (_stateLock)
        {
            _sessionActive = false;
            _creditBeingStarted = null;
        }
    }

    public Task DisableCashlessAsync(CancellationToken cancellationToken = default)
        => SendCommandAsync("C,0", cancellationToken);

    private async Task SendCommandAsync(string command, CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (command.Contains('\r') || command.Contains('\n'))
            throw new ArgumentException("El comando no debe incluir saltos de línea.", nameof(command));

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            _port.Write(command + "\n");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<string> SendAndWaitAsync(
        string command,
        Func<string, bool> matcher,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<string> waiter;
        lock (_stateLock)
        {
            if (_commandWaiter is not null)
                throw new InvalidOperationException("Ya hay un comando de configuración esperando respuesta.");
            waiter = NewWaiter();
            _commandWaiter = waiter;
            _commandMatcher = matcher;
        }

        try
        {
            await SendCommandAsync(command, cancellationToken);
            return await waiter.Task.WaitAsync(timeout, cancellationToken);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_commandWaiter, waiter))
                {
                    _commandWaiter = null;
                    _commandMatcher = null;
                }
            }
        }
    }

    private void ReadLoop(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var line = _port.ReadLine().Trim('\r', '\n', ' ', '\t');
                if (line.Length > 0)
                    HandleLine(line);
            }
            catch (TimeoutException)
            {
                // Lectura periódica para que la cancelación/cierre del puerto sea responsive.
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested || !_port.IsOpen)
            {
                break;
            }
            catch (Exception ex)
            {
                _connectionFaulted = true;
                Diagnostic?.Invoke($"Error leyendo {_port.PortName}: {ex.Message}");
                break;
            }
        }
    }

    private void HandleLine(string line)
    {
        MessageReceived?.Invoke(line);

        TaskCompletionSource<string>? enableWaiter = null;
        TaskCompletionSource<string>? creditWaiter = null;
        TaskCompletionSource<string>? commandWaiter = null;
        VendRequest? vendRequest = null;
        string? vendFinished = null;
        bool enabled = false;

        lock (_stateLock)
        {
            if (line.Equals("c,STATUS,ENABLED", StringComparison.OrdinalIgnoreCase))
            {
                _cashlessEnabled = true;
                _sessionActive = false;
                enabled = true;
                enableWaiter = _enableWaiter;
            }
            else if (line.StartsWith("c,STATUS,DISABLED", StringComparison.OrdinalIgnoreCase) ||
                     line.StartsWith("c,STATUS,INACTIVE", StringComparison.OrdinalIgnoreCase))
            {
                _cashlessEnabled = false;
                _sessionActive = false;
            }
            else if (line.Equals("c,STATUS,IDLE", StringComparison.OrdinalIgnoreCase))
            {
                _sessionActive = false;
            }
            else if (line.StartsWith("c,STATUS,IDLE,", StringComparison.OrdinalIgnoreCase))
            {
                var parts = line.Split(',');
                if (parts.Length >= 4 && TryParseAmount(parts[3], out var acceptedAmount))
                {
                    _sessionActive = true;
                    if (_creditWaiter is not null && _creditBeingStarted == acceptedAmount)
                    {
                        _stateUncertain = false;
                        creditWaiter = _creditWaiter;
                    }
                }
            }
            else if (line.StartsWith("c,STATUS,VEND,", StringComparison.OrdinalIgnoreCase))
            {
                var parts = line.Split(',');
                if (parts.Length >= 4 && TryParseAmount(parts[3], out var requestedAmount))
                {
                    int? productId = parts.Length >= 5 && int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                        ? id
                        : null;
                    _pendingVendAmount = requestedAmount;
                    _vendDecisionSent = false;
                    vendRequest = new VendRequest(requestedAmount, productId, line);
                }
            }
            else if (line.Equals("c,VEND,SUCCESS", StringComparison.OrdinalIgnoreCase) ||
                     line.StartsWith("c,ERR,VEND", StringComparison.OrdinalIgnoreCase))
            {
                _pendingVendAmount = null;
                _vendDecisionSent = false;
                vendFinished = line;
            }

            if (line.StartsWith("c,ERR", StringComparison.OrdinalIgnoreCase))
            {
                if (!line.Contains("cashless is on", StringComparison.OrdinalIgnoreCase))
                    enableWaiter ??= _enableWaiter;
                creditWaiter ??= _creditWaiter;
            }

            if (_commandWaiter is not null && _commandMatcher?.Invoke(line) == true)
                commandWaiter = _commandWaiter;
        }

        if (enabled)
            enableWaiter?.TrySetResult(line);

        if (line.StartsWith("c,ERR", StringComparison.OrdinalIgnoreCase))
        {
            if (!line.Contains("cashless is on", StringComparison.OrdinalIgnoreCase))
                enableWaiter?.TrySetResult(line);
            creditWaiter?.TrySetResult(line);
        }

        if (creditWaiter is not null && !line.StartsWith("c,ERR", StringComparison.OrdinalIgnoreCase))
            creditWaiter.TrySetResult(line);

        commandWaiter?.TrySetResult(line);

        if (vendRequest is not null)
            VendRequested?.Invoke(vendRequest);
        if (vendFinished is not null)
            VendFinished?.Invoke(vendFinished);
    }

    private static string FormatAmount(decimal amount)
        => amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static bool TryParseAmount(string value, out decimal amount)
        => decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out amount);

    private static void ValidateAmount(decimal amount)
    {
        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount), "El crédito debe ser mayor que cero.");
        if (decimal.Round(amount, 2, MidpointRounding.AwayFromZero) != amount)
            throw new ArgumentException("El importe debe tener como máximo dos decimales.", nameof(amount));
    }

    private static void ValidateConfiguration(CashlessConfiguration configuration)
    {
        if (configuration.CurrencyCode is null || !System.Text.RegularExpressions.Regex.IsMatch(
                configuration.CurrencyCode, "^0x[0-9A-Fa-f]{4}$"))
            throw new ArgumentException("CurrencyCode debe tener formato 0xNNNN (por ejemplo, 0x1068 para BOB).", nameof(configuration));
        if (configuration.DecimalPlaces is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(configuration), "DecimalPlaces debe estar entre 0 y 3.");
        if (configuration.ScaleFactor is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(configuration), "ScaleFactor debe estar entre 1 y 100.");
        if (configuration.Address is not ("0x10" or "0x60"))
            throw new ArgumentException("Address solo puede ser 0x10 o 0x60.", nameof(configuration));
    }

    private static TaskCompletionSource<string> NewWaiter()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void EnsureConnected()
    {
        if (!_port.IsOpen)
            throw new InvalidOperationException("El puerto Qibixx no está abierto.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_readerCts is not null)
        {
            await _readerCts.CancelAsync();
            if (_port.IsOpen)
                _port.Close();
            if (_readerTask is not null)
            {
                try { await _readerTask.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException) { }
            }
            _readerCts.Dispose();
        }

        _port.Dispose();
        _writeLock.Dispose();
    }
}
