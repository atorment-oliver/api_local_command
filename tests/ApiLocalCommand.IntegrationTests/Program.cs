using QibixxMdbCashless;

await VerifyAccumulatedCreditClosesPreviousSession();
await VerifySuccessfulVendKeepsUnusedBalance();
await VerifyNewPaymentCancelsPendingVendBeforeRestart();
await VerifyPaymentDuringVendIsAddedAfterVendFinishes();
Console.WriteLine("Pruebas de integración del controlador Qibixx aprobadas (4/4).");

static async Task VerifyAccumulatedCreditClosesPreviousSession()
{
    var device = new FakeCashlessDevice();
    await using var controller = new AutomaticCreditController(device);

    await controller.SendPaidCreditAsync(1m);
    await controller.SendPaidCreditAsync(2m);

    Assert(device.StartedAmounts.SequenceEqual(new[] { 1m, 3m }), "El segundo crédito debe iniciar una sesión nueva con el saldo acumulado.");
    Assert(device.StopCount == 1, "La sesión anterior debe cerrarse antes de iniciar la nueva.");
    Assert(controller.AvailableBalance == 3m, "El saldo acumulado debe mantenerse en el controlador.");
}

static async Task VerifySuccessfulVendKeepsUnusedBalance()
{
    var device = new FakeCashlessDevice();
    await using var controller = new AutomaticCreditController(device);
    await controller.SendPaidCreditAsync(5m);

    device.RaiseVend(2m);
    Assert(device.ApprovedCount == 1, "La selección debe aprobarse si hay saldo suficiente.");
    Assert(controller.AvailableBalance == 3m, "El controlador debe descontar el precio autorizado.");

    device.FinishVend("c,VEND,SUCCESS");
    Assert(controller.AvailableBalance == 3m, "Una venta exitosa debe conservar el saldo restante.");
}

static async Task VerifyNewPaymentCancelsPendingVendBeforeRestart()
{
    var device = new FakeCashlessDevice();
    await using var controller = new AutomaticCreditController(device);
    await controller.SendPaidCreditAsync(1m);

    device.IsVendPending = true;
    await controller.SendPaidCreditAsync(1m);

    Assert(device.CancelPendingCount == 1, "Debe rechazar la solicitud VEND vieja antes de reemplazar la sesión.");
    Assert(device.StopCount == 1, "Debe cerrar la sesión vieja.");
    Assert(device.StartedAmounts.SequenceEqual(new[] { 1m, 2m }), "Debe abrir una nueva sesión con ambos créditos.");
}

static async Task VerifyPaymentDuringVendIsAddedAfterVendFinishes()
{
    var device = new FakeCashlessDevice();
    await using var controller = new AutomaticCreditController(device);
    await controller.SendPaidCreditAsync(5m);

    device.RaiseVend(2m);
    Assert(device.ApprovedCount == 1, "La primera venta debe reservar el importe solicitado.");
    var nextPayment = controller.SendPaidCreditAsync(4m);
    Assert(!nextPayment.IsCompleted, "El pago nuevo debe esperar a que la venta activa termine.");
    Assert(controller.AvailableBalance == 7m, "El pago nuevo debe sumarse al saldo restante reservado.");

    device.FinishVend("c,VEND,SUCCESS");
    await nextPayment;
    Assert(device.StopCount == 1, "Después de la venta debe cerrar la sesión anterior.");
    Assert(device.StartedAmounts.SequenceEqual(new[] { 5m, 7m }), "La sesión siguiente debe incluir saldo sobrante y pago nuevo.");
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class FakeCashlessDevice : IQibixxCashlessDevice
{
    public event Action<VendRequest>? VendRequested;
    public event Action<string>? VendFinished;
    public bool IsVendPending { get; set; }
    public bool IsSessionActive { get; private set; }
    public List<decimal> StartedAmounts { get; } = [];
    public int StopCount { get; private set; }
    public int CancelPendingCount { get; private set; }
    public int ApprovedCount { get; private set; }
    public int DeniedCount { get; private set; }

    public Task<string> StartCreditSessionAsync(decimal amount, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        StartedAmounts.Add(amount);
        IsSessionActive = true;
        return Task.FromResult($"c,STATUS,IDLE,{amount:0.00}");
    }

    public Task StopSessionAsync(CancellationToken cancellationToken = default)
    {
        StopCount++;
        IsSessionActive = false;
        return Task.CompletedTask;
    }

    public Task ApproveCurrentVendAsync(CancellationToken cancellationToken = default)
    {
        ApprovedCount++;
        IsVendPending = false;
        return Task.CompletedTask;
    }

    public Task DenyCurrentVendAsync(CancellationToken cancellationToken = default)
    {
        DeniedCount++;
        IsVendPending = false;
        return Task.CompletedTask;
    }

    public Task CancelPendingVendAsync(CancellationToken cancellationToken = default)
    {
        if (IsVendPending)
        {
            CancelPendingCount++;
            IsVendPending = false;
        }
        return Task.CompletedTask;
    }

    public void RaiseVend(decimal amount)
    {
        IsVendPending = true;
        VendRequested?.Invoke(new VendRequest(amount, 1, $"c,STATUS,VEND,{amount:0.00},1"));
    }

    public void FinishVend(string result)
    {
        IsVendPending = false;
        VendFinished?.Invoke(result);
    }
}
