namespace QibixxMdbCashless;

/// <summary>
/// Adapta el lector Qibixx a una aplicación de pagos: acepta crédito ya cobrado,
/// inicia la sesión y responde automáticamente a las solicitudes de producto.
/// Mantén una única instancia mientras la aplicación esté ejecutándose.
/// </summary>
public sealed class AutomaticCreditController : IAsyncDisposable
{
    private readonly IQibixxCashlessDevice _device;
    private readonly SemaphoreSlim _creditGate = new(1, 1);
    private readonly object _sync = new();
    private decimal _availableBalance;
    private decimal? _reservedVend;
    private TaskCompletionSource<string>? _vendFinishedWaiter;

    public event Action<string>? Diagnostic;

    public decimal AvailableBalance
    {
        get { lock (_sync) return _availableBalance; }
    }

    public AutomaticCreditController(IQibixxCashlessDevice device)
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
        var paymentAdded = false;
        while (true)
        {
            await _creditGate.WaitAsync(cancellationToken);
            Task<string>? waitForVend = null;
            try
            {
                decimal previousBalance = 0;
                decimal newBalance = 0;
                lock (_sync)
                {
                    if (_reservedVend is not null)
                    {
                        if (!paymentAdded)
                        {
                            _availableBalance = checked(_availableBalance + amount);
                            paymentAdded = true;
                        }
                        waitForVend = _vendFinishedWaiter?.Task
                            ?? throw new InvalidOperationException("La venta reservada no tiene señal de finalización.");
                    }
                    else
                    {
                        previousBalance = _availableBalance;
                        newBalance = paymentAdded ? previousBalance : checked(previousBalance + amount);
                        _availableBalance = newBalance;
                        paymentAdded = true;
                    }
                }

                if (waitForVend is not null)
                {
                    Diagnostic?.Invoke($"Pago acumulado; esperando que termine la venta activa antes de reemplazar la sesión. Saldo: {AvailableBalance:0.00}.");
                }
                else
                {
                    // El Qibixx Cashless Slave no expone una consulta independiente del saldo.
                    // El importe pendiente se mantiene aquí y se vuelve a iniciar la sesión con
                    // saldo anterior + pago nuevo.
                    if (previousBalance > 0 || _device.IsVendPending || _device.IsSessionActive)
                    {
                        await _device.CancelPendingVendAsync(cancellationToken);
                        await _device.StopSessionAsync(cancellationToken);
                    }

                    var response = await _device.StartCreditSessionAsync(newBalance, cancellationToken: cancellationToken);
                    Diagnostic?.Invoke($"Sesión anterior cerrada; nuevo crédito acumulado: {newBalance:0.00}.");
                    return response;
                }
            }
            catch (Exception ex)
            {
                // El pago ya fue recibido. Conserva el importe acumulado para que el
                // siguiente intento no pierda saldo; el error se devuelve al llamador.
                Diagnostic?.Invoke($"No se confirmó la sesión acumulada: {ex.Message}");
                throw;
            }
            finally
            {
                _creditGate.Release();
            }

            if (waitForVend is not null)
                await waitForVend.WaitAsync(cancellationToken);
        }
    }

    private async void OnVendRequested(VendRequest request)
    {
        await _creditGate.WaitAsync();
        try
        {
            // Puede ser un evento que quedó en cola mientras se cancelaba la sesión
            // anterior para acumular un pago nuevo.
            if (!_device.IsVendPending)
                return;

            bool canPay;
            lock (_sync)
            {
                canPay = _reservedVend is null && request.Amount <= _availableBalance;
                if (canPay)
                {
                    _availableBalance -= request.Amount;
                    _reservedVend = request.Amount;
                    _vendFinishedWaiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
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
                TaskCompletionSource<string>? waiter = null;
                lock (_sync)
                {
                    if (_reservedVend is not null)
                    {
                        _availableBalance += _reservedVend.Value;
                        _reservedVend = null;
                        waiter = _vendFinishedWaiter;
                        _vendFinishedWaiter = null;
                    }
                }
                waiter?.TrySetResult("vend response failed");
                Diagnostic?.Invoke($"No se pudo responder a la solicitud de venta: {ex.Message}");
            }
        }
        finally
        {
            _creditGate.Release();
        }
    }

    private void OnVendFinished(string result)
    {
        TaskCompletionSource<string>? waiter;
        lock (_sync)
        {
            if (result.StartsWith("c,ERR,VEND", StringComparison.OrdinalIgnoreCase) && _reservedVend is not null)
                _availableBalance += _reservedVend.Value;

            _reservedVend = null;
            waiter = _vendFinishedWaiter;
            _vendFinishedWaiter = null;
            // Conserva saldo sobrante después de una venta exitosa; un error devuelve
            // el importe reservado. El siguiente pago inicia una sesión nueva acumulada.
        }
        waiter?.TrySetResult(result);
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
