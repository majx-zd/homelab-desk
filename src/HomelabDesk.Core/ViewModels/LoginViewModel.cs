using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxmoxDesk.Api;
using ProxmoxDesk.Services;

namespace ProxmoxDesk.ViewModels;

public partial class LoginViewModel : ObservableObject
{
    private readonly AppSettings _settings;

    public LoginViewModel(AppSettings settings)
    {
        _settings = settings;
        foreach (var p in settings.Profiles) Profiles.Add(p);
        SelectedProfile = Profiles.FirstOrDefault(p => p.DisplayName == settings.LastProfile) ?? Profiles.FirstOrDefault();
    }

    public event Action? RequestClose;

    public ObservableCollection<ConnectionProfile> Profiles { get; } = new();
    public ProxmoxClient? Result { get; private set; }
    public AppSettings Settings => _settings;
    public string RememberText => Services.Platform.IsMobile ? "Remember password / secret on this phone" : "Remember password / secret on this PC";

    [ObservableProperty] private ConnectionProfile? _selectedProfile;
    [ObservableProperty] private string _profileName = "";
    [ObservableProperty] private string _host = "";
    [ObservableProperty] private int _port = 8006;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsPasswordAuth))] private bool _isTokenAuth;
    [ObservableProperty] private string _username = "root";
    [ObservableProperty] private string _realm = "pam";
    [ObservableProperty] private string _tokenId = "";
    [ObservableProperty] private string _secret = "";
    [ObservableProperty] private string _otp = "";
    [ObservableProperty] private bool _remember;
    [ObservableProperty] private string? _trustedFingerprint;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasError))] private string? _error;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPendingCertificate))] private string? _pendingFingerprint;
    [ObservableProperty] private bool _isBusy;

    public bool IsPasswordAuth { get => !IsTokenAuth; set => IsTokenAuth = !value; }
    public bool HasError => !string.IsNullOrEmpty(Error);
    public bool HasPendingCertificate => !string.IsNullOrEmpty(PendingFingerprint);

    partial void OnSelectedProfileChanged(ConnectionProfile? value)
    {
        if (value is null) return;
        ProfileName = value.Name;
        Host = value.Host;
        Port = value.Port;
        IsTokenAuth = value.AuthMode == AuthMode.ApiToken;
        Username = value.Username;
        Realm = value.Realm;
        TokenId = value.TokenId;
        Remember = value.RememberSecret;
        TrustedFingerprint = value.TrustedFingerprint;
        Secret = ProfileStore.Unprotect(value.ProtectedSecret) ?? "";
        Otp = "";
        Error = null;
        PendingFingerprint = null;
    }

    [RelayCommand]
    private void NewProfile()
    {
        SelectedProfile = null;
        ProfileName = "";
        Host = "";
        Port = 8006;
        IsTokenAuth = false;
        Username = "root";
        Realm = "pam";
        TokenId = "";
        Secret = "";
        Remember = false;
        TrustedFingerprint = null;
        Error = null;
        PendingFingerprint = null;
    }

    [RelayCommand]
    private void DeleteProfile()
    {
        if (SelectedProfile is not { } p) return;
        _settings.Profiles.Remove(p);
        Profiles.Remove(p);
        ProfileStore.Save(_settings);
        NewProfile();
    }

    [RelayCommand]
    private async Task TrustAndConnect()
    {
        TrustedFingerprint = PendingFingerprint;
        PendingFingerprint = null;
        await Connect();
    }

    [RelayCommand]
    private async Task Connect()
    {
        Error = null;
        var host = Host.Trim();
        if (host.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) host = host[8..];
        host = host.TrimEnd('/');
        if (host.Contains(':') && !host.StartsWith('[') && int.TryParse(host[(host.LastIndexOf(':') + 1)..], out var p))
        {
            Port = p;
            host = host[..host.LastIndexOf(':')];
        }
        Host = host;

        if (string.IsNullOrWhiteSpace(host)) { Error = "Enter the Proxmox host name or IP."; return; }
        if (IsTokenAuth && !TokenId.Contains('!')) { Error = "Token ID must look like user@realm!tokenname."; return; }
        if (string.IsNullOrEmpty(Secret)) { Error = IsTokenAuth ? "Enter the token secret." : "Enter the password."; return; }

        var profile = SelectedProfile ?? new ConnectionProfile();
        profile.Name = string.IsNullOrWhiteSpace(ProfileName) ? host : ProfileName.Trim();
        profile.Host = host;
        profile.Port = Port;
        profile.AuthMode = IsTokenAuth ? AuthMode.ApiToken : AuthMode.Password;
        profile.Username = Username.Trim();
        profile.Realm = string.IsNullOrWhiteSpace(Realm) ? "pam" : Realm.Trim();
        profile.TokenId = TokenId.Trim();
        profile.TrustedFingerprint = TrustedFingerprint;
        profile.RememberSecret = Remember;

        IsBusy = true;
        var client = new ProxmoxClient(profile);
        try
        {
            await client.LoginAsync(Secret, Otp);
        }
        catch (UntrustedCertificateException ex)
        {
            client.Dispose();
            PendingFingerprint = ex.Fingerprint;
            Error = $"{host} uses a certificate {Services.Platform.ThisDevice} doesn't trust (normal for a default Proxmox install). " +
                    "Check the fingerprint matches the one in Proxmox under Node › System › Certificates, then trust it.";
            IsBusy = false;
            return;
        }
        catch (Exception ex)
        {
            client.Dispose();
            Error = ex is HttpRequestException hre ? $"Can't reach {host}:{Port}: {hre.Message}" : ex.Message;
            IsBusy = false;
            return;
        }

        profile.ProtectedSecret = Remember ? ProfileStore.Protect(Secret) : null;
        if (!_settings.Profiles.Contains(profile)) _settings.Profiles.Add(profile);
        _settings.LastProfile = profile.DisplayName;
        try { ProfileStore.Save(_settings); } catch { /* non-fatal */ }

        IsBusy = false;
        Result = client;
        RequestClose?.Invoke();
    }
}
