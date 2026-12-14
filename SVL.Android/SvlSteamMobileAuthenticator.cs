using SteamKit2.Authentication;
using SVL.Avalonia.Services;

namespace SVL.Android;

/// <summary>只负责向界面请求用户确认或一次性验证码，不保存凭据。</summary>
internal sealed class SvlSteamMobileAuthenticator(
    bool preferGuardCode,
    Func<SteamMobileGuardPrompt, CancellationToken, Task<string>> requestCode,
    Action<string> statusChanged) : IAuthenticator
{
    private CancellationToken _attemptToken;

    public void SetAttemptToken(CancellationToken token) => _attemptToken = token;

    public Task<bool> AcceptDeviceConfirmationAsync()
    {
        _attemptToken.ThrowIfCancellationRequested();
        statusChanged(preferGuardCode
            ? "正在请求 Steam Guard 验证码方式…"
            : "请打开 Steam App，在通知或 Steam Guard 页面确认本次登录。");
        return Task.FromResult(!preferGuardCode);
    }

    public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) =>
        RequestAsync(false, previousCodeWasIncorrect);

    public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) =>
        RequestAsync(true, previousCodeWasIncorrect);

    private Task<string> RequestAsync(bool isEmail, bool previousCodeWasIncorrect)
    {
        _attemptToken.ThrowIfCancellationRequested();
        return requestCode(new SteamMobileGuardPrompt(isEmail, previousCodeWasIncorrect), _attemptToken);
    }
}
