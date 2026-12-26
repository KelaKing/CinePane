using System;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Security.Credentials;

namespace CinePane.Jellyfin;

internal static class LoginVault
{
    // Keep the original vault key so logins saved before the rename still work.
    private const string Resource = "JellyfinWinUI.SavedLogin";
    private const string Account = "Default";
    private const int NotFound = unchecked((int)0x80070490);

    internal static void Save(SavedLogin login)
    {
        try { new PasswordVault().Add(new PasswordCredential(Resource, Account, JsonSerializer.Serialize(login))); }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            throw new JellyfinException("无法写入 Windows 凭据保管箱，请取消记住登录后重试。");
        }
    }

    internal static SavedLogin Load()
    {
        try
        {
            var credential = new PasswordVault().Retrieve(Resource, Account);
            credential.RetrievePassword();
            var login = JsonSerializer.Deserialize<SavedLogin>(credential.Password);
            if (login == null || string.IsNullOrEmpty(login.Server) || string.IsNullOrEmpty(login.ServerId) ||
                string.IsNullOrEmpty(login.DeviceId) || string.IsNullOrEmpty(login.Token))
                throw new JsonException();
            return login;
        }
        catch (Exception ex) when (ex.HResult == NotFound) { throw new JellyfinException("本机没有保存登录，请先输入账号。"); }
        catch (JsonException) { throw new JellyfinException("保存的登录无效，请重新登录。"); }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            throw new JellyfinException("无法读取 Windows 凭据保管箱，请手动登录。");
        }
    }

    internal static void Remove()
    {
        try
        {
            var vault = new PasswordVault();
            vault.Remove(vault.Retrieve(Resource, Account));
        }
        catch (Exception ex) when (ex.HResult == NotFound) { /* Already signed out on this device. */ }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            throw new JellyfinException("未能从 Windows 凭据保管箱删除登录，请在凭据管理器中移除。");
        }
    }
}
