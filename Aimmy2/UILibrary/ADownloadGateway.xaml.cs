using Other;
using Whales2.Other;
using System.IO;
using System.Windows.Controls;

namespace Whales2.UILibrary
{
    /// <summary>
    /// A file in the Aimmy repository's models or configs folder, with a download button. The download goes through
    /// CommunityDownloader (GitHub only, size checked against GitHub's listing, configs cleaned of device settings);
    /// clicking again while it downloads stops it.
    /// </summary>
    public partial class ADownloadGateway : UserControl
    {
        private const string DownloadGlyph = "\xE896";
        private const string StopGlyph = "\xE711";

        private readonly RepoFile _file;
        private readonly string _folder;
        private readonly CommunityDownloader _downloader;
        private readonly Func<ConfigImportRules> _configRules;
        private CancellationTokenSource? _download;

        /// <param name="folder">"models" or "configs": the Aimmy folder and the bin folder it goes to.</param>
        internal ADownloadGateway(RepoFile file, string folder, CommunityDownloader downloader, Func<ConfigImportRules> configRules)
        {
            InitializeComponent();
            _file = file;
            _folder = folder;
            _downloader = downloader;
            _configRules = configRules;

            Title.Content = file.Name;
            SizeText.Text = CommunityDownloader.FormatSize(file.Size);
            DownloadButton.ToolTip = "Download";
            DownloadButton.Click += async (_, _) => await DownloadOrStopAsync();
        }

        private async Task DownloadOrStopAsync()
        {
            if (_download != null)
            {
                _download.Cancel();
                return;
            }

            using var download = new CancellationTokenSource();
            _download = download;
            DownloadButton.Content = StopGlyph;
            DownloadButton.ToolTip = "Stop the download";
            DownloadProgress.Value = 0;
            try
            {
                var kind = _folder == "configs" ? CatalogKind.Config : CatalogKind.Model;
                var request = new CommunityDownload(
                    new Uri(AppInfo.CommunityFileUrl(_folder, _file.Name)),
                    _file.Name,
                    kind,
                    Path.Combine("bin", _folder),
                    _file.Size,
                    Sha256: null,
                    kind == CatalogKind.Config ? _configRules() : null);

                var result = await _downloader.DownloadAsync(request, new Progress<double>(p => DownloadProgress.Value = p * 100), download.Token);
                switch (result.Status)
                {
                    case DownloadStatus.Done:
                        LogManager.Log(LogManager.LogLevel.Info, kind == CatalogKind.Config
                            ? $"Downloaded {_file.Name}. Find it under Local Configs; it doesn't change your device settings."
                            : $"Downloaded {_file.Name}. Find it under Local Models.", true);
                        RemoveFromParent();
                        break;
                    case DownloadStatus.AlreadyThere:
                        LogManager.Log(LogManager.LogLevel.Info, result.Message, true);
                        RemoveFromParent();
                        break;
                    case DownloadStatus.Failed:
                        LogManager.Log(LogManager.LogLevel.Error, result.Message, true, 6000);
                        break;
                }
            }
            catch (Exception ex)
            {
                LogManager.Log(LogManager.LogLevel.Error, $"Couldn't download {_file.Name}: {ex.Message}", true, 6000);
            }
            finally
            {
                _download = null;
                DownloadButton.Content = DownloadGlyph;
                DownloadButton.ToolTip = "Download";
                DownloadProgress.Value = 0;
            }
        }

        private void RemoveFromParent()
        {
            if (Parent is Panel panel) panel.Children.Remove(this);
        }
    }
}
