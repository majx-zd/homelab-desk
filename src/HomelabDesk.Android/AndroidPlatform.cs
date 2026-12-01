using System.Text;
using Android.Content;
using Android.Security.Keystore;
using Android.Views;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using ProxmoxDesk.Services;
using Uri = Android.Net.Uri;

namespace ProxmoxDesk.Android;

/// <summary>Android versions of the things the desktop app does with Windows tools: Remote Desktop and SSH open
/// in other apps, saved passwords are encrypted with a key from the Android keystore.</summary>
internal static class AndroidPlatform
{
    private const string KeyAlias = "homelabdesk-secrets";
    private const string FileAuthority = "io.homelabdesk.app.files";

    public static void Install(MainActivity activity)
    {
        Platform.IsMobile = true;
        Platform.DataDirectory = activity.FilesDir?.AbsolutePath;
        Platform.LaunchRdp = LaunchRdp;
        Platform.LaunchSsh = LaunchSsh;
        Platform.ProtectBytes = Encrypt;
        Platform.UnprotectBytes = Decrypt;
        Platform.SetImmersive = SetImmersive;
    }

    private static Context Ctx => (Context?)MainActivity.Current ?? global::Android.App.Application.Context;

    // ------------------------------------------------------------ Remote Desktop

    /// <summary>Microsoft's Remote Desktop / Windows App understands rdp:// links; other clients (aFreeRDP …) open .rdp files.</summary>
    private static string? LaunchRdp(RdpRequest r)
    {
        var addr = r.Port == 3389 ? r.Host : $"{r.Host}:{r.Port}";
        var link = "rdp://full%20address=s:" + Uri.Encode(addr);
        if (r.User.Length > 0) link += "&username=s:" + Uri.Encode(r.User);
        if (TryStart(new Intent(Intent.ActionView, Uri.Parse(link)))) return null;

        try
        {
            var dir = new Java.IO.File(Ctx.CacheDir, "rdp");
            dir.Mkdirs();
            var safe = string.Concat(r.Name.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_'));
            if (safe.Length == 0) safe = "server";
            var file = new Java.IO.File(dir, safe + ".rdp");
            var lines = new List<string> { $"full address:s:{addr}", "screen mode id:i:2", "dynamic resolution:i:1", "prompt for credentials:i:0" };
            if (r.User.Length > 0) lines.Add($"username:s:{r.User}");
            File.WriteAllText(file.AbsolutePath, string.Join("\r\n", lines) + "\r\n");
            var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(Ctx, FileAuthority, file);
            var view = new Intent(Intent.ActionView);
            view.SetDataAndType(uri, "application/x-rdp");
            view.AddFlags(ActivityFlags.GrantReadUriPermission);
            if (TryStart(view)) return null;
        }
        catch (Exception ex)
        {
            return "Couldn't hand the connection to a Remote Desktop app: " + ex.Message;
        }
        return "No Remote Desktop app found on this phone.\n\nInstall Microsoft's 'Windows App' (Remote Desktop) or aFreeRDP from the Play Store, then try again. " +
               $"Connect to {addr}" + (r.User.Length > 0 ? $" as {r.User}." : ".");
    }

    // ------------------------------------------------------------ SSH

    /// <summary>ssh://user@host:port is handled by Termius, JuiceSSH, ConnectBot and most other SSH apps.</summary>
    private static string? LaunchSsh(string user, string host, int port)
    {
        var target = (string.IsNullOrWhiteSpace(user) ? "" : Uri.Encode(user) + "@") + (host.Contains(':') ? $"[{host}]" : host);
        var link = $"ssh://{target}" + (port is > 0 and not 22 ? $":{port}" : "");
        if (TryStart(new Intent(Intent.ActionView, Uri.Parse(link)))) return null;
        return "No SSH app found on this phone.\n\nInstall an SSH app such as Termius, JuiceSSH or ConnectBot, then try again. " +
               $"Or connect by hand to {(string.IsNullOrWhiteSpace(user) ? host : user + "@" + host)}" + (port is > 0 and not 22 ? $" port {port}." : ".");
    }

    private static bool TryStart(Intent intent)
    {
        try
        {
            intent.AddFlags(ActivityFlags.NewTask);
            (MainActivity.Current ?? Ctx).StartActivity(intent);
            return true;
        }
        catch (ActivityNotFoundException) { return false; }
    }

    // ------------------------------------------------------------ saved passwords

    private static IKey GetKey()
    {
        var ks = KeyStore.GetInstance("AndroidKeyStore")!;
        ks.Load(null);
        if (ks.GetKey(KeyAlias, null) is IKey existing) return existing;
        var gen = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
        gen.Init(new KeyGenParameterSpec.Builder(KeyAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .Build());
        return gen.GenerateKey()!;
    }

    /// <summary>AES-GCM with a key that never leaves the keystore. Layout: "AKS1" | iv length | iv | ciphertext.</summary>
    private static byte[] Encrypt(byte[] data)
    {
        var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        cipher.Init(CipherMode.EncryptMode, GetKey());
        var iv = cipher.GetIV()!;
        var ct = cipher.DoFinal(data)!;
        var magic = Encoding.ASCII.GetBytes("AKS1");
        return magic.Concat(new[] { (byte)iv.Length }).Concat(iv).Concat(ct).ToArray();
    }

    private static byte[] Decrypt(byte[] blob)
    {
        if (blob.Length < 6 || Encoding.ASCII.GetString(blob, 0, 4) != "AKS1") return blob;   // not encrypted (older data)
        int n = blob[4];
        var iv = blob.AsSpan(5, n).ToArray();
        var ct = blob.AsSpan(5 + n).ToArray();
        var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        cipher.Init(CipherMode.DecryptMode, GetKey(), new GCMParameterSpec(128, iv));
        return cipher.DoFinal(ct)!;
    }

    // ------------------------------------------------------------ full-screen console

    private static void SetImmersive(bool on)
    {
        var window = MainActivity.Current?.Window;
        if (window is null) return;
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && window.InsetsController is { } ic)
        {
            var bars = WindowInsets.Type.StatusBars() | WindowInsets.Type.NavigationBars();
            if (on)
            {
                ic.Hide(bars);
                ic.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
            }
            else ic.Show(bars);
        }
        else
        {
#pragma warning disable CA1422, CS0618
            window.DecorView.SystemUiFlags = on
                ? SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation | SystemUiFlags.ImmersiveSticky
                : SystemUiFlags.Visible;
#pragma warning restore CA1422, CS0618
        }
    }
}
