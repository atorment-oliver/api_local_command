namespace QibixxMdbCashless;

public interface IQibixxCashlessDevice
{
    event Action<VendRequest>? VendRequested;
    event Action<string>? VendFinished;
    bool IsSessionActive { get; }
    bool IsVendPending { get; }
    Task<string> StartCreditSessionAsync(decimal amount, TimeSpan? timeout = null, CancellationToken cancellationToken = default);
    Task StopSessionAsync(CancellationToken cancellationToken = default);
    Task ApproveCurrentVendAsync(CancellationToken cancellationToken = default);
    Task DenyCurrentVendAsync(CancellationToken cancellationToken = default);
    Task CancelPendingVendAsync(CancellationToken cancellationToken = default);
}
