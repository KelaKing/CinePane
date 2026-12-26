using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Security.Credentials;

namespace CinePane.Jellyfin;

internal sealed record SavedAccount(string Key, SavedLogin? Login)
{
    public string Label => Login == null ? "登录信息无效，请移除后重新登录" :
        $"{Login.UserName ?? "已保存的账号"}  ·  {Login.Server}";
}

internal static class LoginVault
{
    // Enumerating the original resource also finds the old single "Default" credential.
    private static readonly string Resource = "JellyfinWinUI.SavedLogin" + App.ProfileSuffix;
    private const int NotFound = unchecked((int)0x80070490);

    internal static void Save(string key, SavedLogin login)
    {
        try { new PasswordVault().Add(new PasswordCredential(Resource, key, JsonSerializer.Serialize(login))); }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            throw new JellyfinException("无法写入 Windows 凭据保管箱，请取消记住登录后重试。");
        }
    }

    internal static SavedAccount[] LoadAll()
    {
        try
        {
            var accounts = new List<SavedAccount>();
            var vault = new PasswordVault();
            IReadOnlyList<PasswordCredential> credentials;
            try { credentials = vault.FindAllByResource(Resource); }
            catch (Exception ex) when (ex.HResult == NotFound) { return []; }
            foreach (var credential in credentials)
            {
                credential.RetrievePassword();
                try
                {
                    var login = JsonSerializer.Deserialize<SavedLogin>(credential.Password);
                    if (login == null || string.IsNullOrEmpty(login.Server) || string.IsNullOrEmpty(login.ServerId) ||
                        string.IsNullOrEmpty(login.DeviceId) || string.IsNullOrEmpty(login.Token))
                        throw new JsonException();
                    accounts.Add(new(credential.UserName, login));
                }
                catch (JsonException) { accounts.Add(new(credential.UserName, null)); }
            }
            return accounts.OrderByDescending(a => a.Login?.LastUsed).ToArray();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            throw new JellyfinException("无法读取 Windows 凭据保管箱，请手动登录。");
        }
    }

    internal static void Remove(string key)
    {
        try
        {
            var vault = new PasswordVault();
            vault.Remove(vault.Retrieve(Resource, key));
        }
        catch (Exception ex) when (ex.HResult == NotFound) { /* Already signed out on this device. */ }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            throw new JellyfinException("未能从 Windows 凭据保管箱删除登录，请在凭据管理器中移除。");
        }
    }
}
