namespace MCPilotUI.Core.Services;

/// <summary>Aksi yang diputuskan oleh <see cref="FallbackStateMachine"/> pada satu tick health check.</summary>
public enum FallbackAction
{
    None,
    SwitchedToBackup,
    SwitchedBackToPrimary,
    BothUnreachableWarning,
}

/// <summary>Hasil evaluasi satu tick Fallback switcher (murni & mudah diuji unit test).</summary>
public sealed record FallbackDecision(
    FallbackAction Action,
    string ActiveTunnel,
    string? LogMessage = null,
    string? ToastMessage = null);

/// <summary>
/// State machine Fallback tunnel (hot standby): kedua tunnel berjalan bersamaan,
/// hanya URL primary yang aktif. Bila primary gagal 3x berturut-turut (atau prosesnya
/// mati) sementara cadangan sehat, URL aktif berpindah instan ke cadangan tanpa restart.
/// Bila primary pulih 3x berturut-turut (atau proses cadangan mati saat primary sehat),
/// URL aktif kembali ke primary.
/// </summary>
public sealed class FallbackStateMachine
{
    public const int FailoverThreshold = 3;
    public const int RecoveryThreshold = 3;
    public const int QuickTunnelMaxWarmupTicks = 6;

    private int _cloudflareFailStreak;
    private int _frpFailStreak;
    private int _cloudflareOkStreak;
    private int _frpOkStreak;
    private int _cloudflareWarmupTicks;

    public string Primary { get; private set; } = "Cloudflare";
    public string ActiveTunnel { get; private set; } = "Cloudflare";

    /// <summary>
    /// Counter generasi: dinaikkan setiap kali streak di-reset agar hasil probe
    /// async yang sudah basi (mulai sebelum reset) dibuang setelah await selesai.
    /// </summary>
    public int Generation { get; private set; }

    public static string NormalizePrimary(string? primary) =>
        string.Equals(primary, "Frp", StringComparison.OrdinalIgnoreCase) ? "Frp" : "Cloudflare";

    /// <summary>Mengubah tunnel primary dan mereset active tunnel + semua streak.</summary>
    public void SetPrimary(string? primary)
    {
        Primary = NormalizePrimary(primary);
        ActiveTunnel = Primary;
        Reset();
    }

    /// <summary>Mereset seluruh streak dan (bila masuk mode Fallback) mengembalikan ActiveTunnel ke Primary.</summary>
    public void ResetForMode(bool isFallbackMode)
    {
        Reset();
        if (isFallbackMode)
        {
            ActiveTunnel = Primary;
        }
    }

    /// <summary>Mereset seluruh streak & warm-up counter serta membatalkan probe in-flight via Generation++.</summary>
    public void Reset()
    {
        _cloudflareFailStreak = 0;
        _frpFailStreak = 0;
        _cloudflareOkStreak = 0;
        _frpOkStreak = 0;
        _cloudflareWarmupTicks = 0;
        Generation++;
    }

    /// <summary>Mengevaluasi satu hasil probe /health paralel untuk mode Fallback.</summary>
    public FallbackDecision Evaluate(
        int capturedGeneration,
        bool isTunnelRunning,
        bool isFrpRunning,
        bool cloudflareWaitingForUrl,
        bool cloudflareOk,
        bool frpOk)
    {
        if (capturedGeneration != Generation || (!isTunnelRunning && !isFrpRunning))
        {
            return new FallbackDecision(FallbackAction.None, ActiveTunnel);
        }

        // Quick Tunnel yang masih menunggu URL tidak dihitung gagal selama masa
        // warm-up terbatas (maks 6 tick, ~30 detik); setelah itu dihitung gagal.
        var waitingForQuickUrl = cloudflareWaitingForUrl;
        if (waitingForQuickUrl)
        {
            _cloudflareWarmupTicks++;
            if (_cloudflareWarmupTicks > QuickTunnelMaxWarmupTicks)
            {
                waitingForQuickUrl = false;
            }
        }
        else
        {
            _cloudflareWarmupTicks = 0;
        }

        if (!waitingForQuickUrl)
        {
            _cloudflareFailStreak = cloudflareOk ? 0 : _cloudflareFailStreak + 1;
            _cloudflareOkStreak = cloudflareOk ? _cloudflareOkStreak + 1 : 0;
        }

        _frpFailStreak = frpOk ? 0 : _frpFailStreak + 1;
        _frpOkStreak = frpOk ? _frpOkStreak + 1 : 0;

        var primaryIsCloudflare = !string.Equals(Primary, "Frp", StringComparison.OrdinalIgnoreCase);
        var primaryName = primaryIsCloudflare ? "Cloudflare" : "Frp";
        var backupName = primaryIsCloudflare ? "Frp" : "Cloudflare";
        var primaryFailStreak = primaryIsCloudflare ? _cloudflareFailStreak : _frpFailStreak;
        var primaryOkStreak = primaryIsCloudflare ? _cloudflareOkStreak : _frpOkStreak;
        var primaryRunning = primaryIsCloudflare ? isTunnelRunning : isFrpRunning;
        var backupRunning = primaryIsCloudflare ? isFrpRunning : isTunnelRunning;
        var primaryOk = primaryIsCloudflare ? cloudflareOk : frpOk;
        var backupOk = primaryIsCloudflare ? frpOk : cloudflareOk;

        if (ActiveTunnel == backupName && !backupRunning && primaryOk)
        {
            ActiveTunnel = primaryName;
            Reset();
            return new FallbackDecision(
                FallbackAction.SwitchedBackToPrimary,
                ActiveTunnel,
                $"Fallback: {backupName} process exited - switched active tunnel back to {primaryName} immediately (hot standby, no restart).",
                $"{backupName} tunnel exited - switched back to {primaryName}.");
        }

        if (ActiveTunnel == primaryName && !primaryRunning && backupOk)
        {
            ActiveTunnel = backupName;
            Reset();
            return new FallbackDecision(
                FallbackAction.SwitchedToBackup,
                ActiveTunnel,
                $"Fallback: {primaryName} process exited - switched active tunnel to {backupName} immediately (hot standby, no restart).",
                $"{primaryName} tunnel exited - switched to {backupName}.");
        }

        if (ActiveTunnel == primaryName && primaryFailStreak >= FailoverThreshold && backupOk)
        {
            ActiveTunnel = backupName;
            Reset();
            return new FallbackDecision(
                FallbackAction.SwitchedToBackup,
                ActiveTunnel,
                $"Fallback: {primaryName} failed {FailoverThreshold}x in a row - switched active tunnel to {backupName} (hot standby, no restart).",
                $"{primaryName} tunnel failed - switched to {backupName}.");
        }

        if (ActiveTunnel == primaryName && primaryFailStreak == FailoverThreshold)
        {
            return new FallbackDecision(
                FallbackAction.BothUnreachableWarning,
                ActiveTunnel,
                $"Fallback: {primaryName} failed {FailoverThreshold}x in a row, but {backupName} is also unreachable - staying on {primaryName}.",
                $"Both tunnels are unreachable - staying on {primaryName}.");
        }

        if (ActiveTunnel == backupName && primaryOkStreak >= RecoveryThreshold)
        {
            ActiveTunnel = primaryName;
            Reset();
            return new FallbackDecision(
                FallbackAction.SwitchedBackToPrimary,
                ActiveTunnel,
                $"Fallback: {primaryName} recovered - switched active tunnel back to {primaryName}.",
                $"{primaryName} tunnel recovered - switched back.");
        }

        return new FallbackDecision(FallbackAction.None, ActiveTunnel);
    }
}
