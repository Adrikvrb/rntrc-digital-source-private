using System.IO;
using Microsoft.Web.WebView2.Core;

namespace RNTRCDigital.Services;

internal static class RntrcBrowserSession
{
    private static readonly object SyncRoot = new();
    private static Task<CoreWebView2Environment>? _environmentTask;

    public static Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        lock (SyncRoot)
        {
            return _environmentTask ??= CreateEnvironmentAsync();
        }
    }

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        var sessionFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Coopertral",
            "RNTRCDigital",
            "PortalSession");
        Directory.CreateDirectory(sessionFolder);
        return await CoreWebView2Environment.CreateAsync(userDataFolder: sessionFolder);
    }
}
