using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using Microsoft.Win32;

namespace GameOverlayMonitor
{
    static class PawnIoSetup
    {
        // Official release asset from https://pawnio.eu/. Update the URL and digest together.
        const string DownloadUrl = "https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe";
        const string ExpectedSha256 = "1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032";

        public static void Run()
        {
            string? directory = null, installer = null;
            try
            {
                using (var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO"))
                    if (service != null) return;

                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = 8 * 1024 * 1024 };
                var bytes = http.GetByteArrayAsync(DownloadUrl).GetAwaiter().GetResult();
                if (Convert.ToHexString(SHA256.HashData(bytes)) != ExpectedSha256)
                    throw new InvalidDataException("PawnIO installer digest does not match the official release.");

                // Stage the elevated installer in an administrator-writable directory, not in user TEMP.
                var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (programFiles.Length == 0) throw new IOException("Program Files directory is unavailable.");
                directory = Directory.CreateDirectory(Path.Combine(programFiles, $"GameOverlayMonitor-PawnIO-{Guid.NewGuid():N}")).FullName;
                installer = Path.Combine(directory, "PawnIO_setup.exe");
                using (var file = new FileStream(installer, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.Write(bytes);

                using var setup = Process.Start(new ProcessStartInfo(installer) { WorkingDirectory = directory })
                    ?? throw new InvalidOperationException("Could not start PawnIO Setup.");
                setup.WaitForExit();
            }
            catch (Exception ex)
            {
                Log.Write(ex);
                MessageBox.Show(UiLanguage.L("Не удалось запустить установщик PawnIO. Его можно скачать с официального сайта: https://pawnio.eu/",
                    "Could not launch the PawnIO installer. Download it from the official website: https://pawnio.eu/"),
                    UiLanguage.AppName + " — PawnIO", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                try
                {
                    if (installer != null) File.Delete(installer);
                    if (directory != null) Directory.Delete(directory);
                }
                catch (Exception ex) { Log.Write(ex); }
            }
        }
    }
}
