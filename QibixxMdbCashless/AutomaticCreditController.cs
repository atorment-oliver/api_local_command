namespace QibixxMdbCashless;

/// <summary>
/// Adapta el lector Qibixx a una aplicación de pagos: acepta crédito ya cobrado,
/// inicia la sesión y responde automáticamente a las solicitudes de producto.
/// Mantén una única instancia mientras la aplicación esté ejecutándose.
/// </summary>
public sealed class AutomaticCreditController : IAsyncDisposable
{
    private readonly QibixxMdbCashlessDevice _device;
    private readonly SemaphoreSlim _creditGate = new(1, 1);
    private readonly object _sync = new();
    private decimal _availableBalance;
    private decimal? _reservedVend;

    public event Action<string>? Diagnostic;

    public AutomaticCreditController(QibixxMdbCashlessDevice device)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _device.VendRequested += OnVendRequested;
        _device.VendFinished += OnVendFinished;
    }

    /// <summary>
    /// Llamar solo después de confirmar el pago. Inicia la sesión cashless;
    /// la autorización del producto solicitado se procesa automáticamente.
    /// </summary>
    public async Task<string> SendPaidCreditAsync(
        decimal amount,
        CancellationToken cancellationToken = default)
    {
        await _creditGate.WaitAsync(cancellationToken);
        try
        {
            lock (_sync)
            {
                if (_reservedVend is not null || _availableBalance > 0)
                    throw new InvalidOperationException("Ya hay crédito/sesión pendiente en la vending.");
                _availableBalance = amount;
            }

            try
            {
                return await _device.StartCreditSessionAsync(amount, cancellationToken: cancellationToken);
            }
            catch
            {
                lock (_sync)
                    _availableBalance = 0;
                throw;
            }
        }
        finally
        {
            _creditGate.Release();
        }
    }

    private async void OnVendRequested(VendRequest request)
    {
        bool canPay;
        lock (_sync)
        {
            canPay = _reservedVend is null && request.Amount <= _availableBalance;
            if (canPay)
            {
                _availableBalance -= request.Amount;
                _reservedVend = request.Amount;
            }
        }

        try
        {
            if (canPay)
            {
                await _device.ApproveCurrentVendAsync();
                Diagnostic?.Invoke($"Autorizado automáticamente: {request.Amount:0.00} (producto {request.ProductId?.ToString() ?? "?"}).");
            }
            else
            {
                await _device.DenyCurrentVendAsync();
                Diagnostic?.Invoke($"Solicitud rechazada: precio {request.Amount:0.00}; saldo disponible insuficiente o ya reservado.");
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (_reservedVend is not null)
                {
                    _availableBalance += _reservedVend.Value;
                    _reservedVend = null;
                }
            }
            Diagnostic?.Invoke($"No se pudo responder a la solicitud de venta: {ex.Message}");
        }
    }

    private void OnVendFinished(string result)
    {
        lock (_sync)
        {
            if (result.StartsWith("c,ERR,VEND", StringComparison.OrdinalIgnoreCase) && _reservedVend is not null)
                _availableBalance += _reservedVend.Value;

            _reservedVend = null;
            // SUCCESS y ERR,VEND son el fin de este ciclo de venta en el Qibixx.
            // No mandar C,STOP tras C,VEND: puede cancelar el ciclo antes del resultado.
            _availableBalance = 0;
        }
        Diagnostic?.Invoke($"Ciclo de venta finalizado: {result}");
    }

    public ValueTask DisposeAsync()
    {
        _device.VendRequested -= OnVendRequested;
        _device.VendFinished -= OnVendFinished;
        _creditGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
