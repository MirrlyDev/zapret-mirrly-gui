using System;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using ZapretMirrlyGUI.Services;

namespace ZapretMirrlyGUI.Pages;

public sealed partial class SupportPage : Page
{
    private const string PrimaryCloudTipsUrl = "https://pay.cloudtips.ru/p/e8c24aee";
    private bool _isFirstLoad = true;

    public SupportPage()
    {
        InitializeComponent();

        var assetsPath = AssetsExtractor.GetAssetsPath();
        var qrPath = Path.Combine(assetsPath, "cloudtips-qr-code.png");
        if (!File.Exists(qrPath))
            qrPath = Path.Combine(AppContext.BaseDirectory, "Assets", "cloudtips-qr-code.png");
        if (File.Exists(qrPath))
            QrCodeImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(qrPath));

        LoadEcoIcon(EcoIcon_proxy, assetsPath, "app_proxy.png");
        LoadEcoIcon(EcoIcon_mirrlygram, assetsPath, "app_mirrlygram.png");
        LoadEcoIcon(EcoIcon_tgproxy, assetsPath, "app_tgproxy.png");
        LoadEcoIcon(EcoIcon_mirrly, assetsPath, "app_mirrly.png");
        LoadEcoIcon(EcoIcon_bench, assetsPath, "app_bench.png");
        LoadEcoIcon(EcoIcon_engine, assetsPath, "app_engine.png");
    }

    private static void LoadEcoIcon(Image? target, string assetsPath, string fileName)
    {
        if (target == null) return;
        var path = Path.Combine(assetsPath, fileName);
        if (!File.Exists(path))
            path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (File.Exists(path))
            target.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path));
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.ApplyToTree(this);
        if (_isFirstLoad)
        {
            _isFirstLoad = false;
            AnimationHelper.AnimateElementEntrance(SupportHeaderPanel, 0, -10, 0.99, 180, 0);
            AnimationHelper.AnimateElementEntrance(SupportQrHeroCard, -12, 0, 0.985, 200, 20);
            AnimationHelper.AnimateElementEntrance(SupportCryptoCard, -12, 0, 0.985, 200, 60);
            AnimationHelper.AnimateElementEntrance(SupportRightColumn, 12, 0, 0.985, 200, 40);
        }
    }

    private void DonateButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppLogger.Error("SupportPage", $"Не удалось открыть ссылку {url}", ex);
            }
        }
    }

    private void CopyDonateLinkButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dp = new DataPackage();
            dp.SetText(PrimaryCloudTipsUrl);
            Clipboard.SetContent(dp);
            AnimationHelper.FlashCopyConfirmationAsync(CopyDonateIcon, "\uE8C8");
            AccessibilityService.Announce(CopyDonateLinkButton, LocalizationService.T("Ссылка CloudTips скопирована.", "CloudTips link copied."));
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SupportPage", "Не удалось скопировать ссылку CloudTips", ex);
        }
    }

    private void CopyCryptoAddress_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string address || string.IsNullOrWhiteSpace(address))
            return;

        try
        {
            var dp = new DataPackage();
            dp.SetText(address);
            Clipboard.SetContent(dp);
            if (btn.Content is FontIcon icon)
            {
                AnimationHelper.FlashCopyConfirmationAsync(icon, "\uE8C8");
            }
            AccessibilityService.Announce(btn, LocalizationService.T("Адрес кошелька скопирован.", "Wallet address copied."));
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SupportPage", "Не удалось скопировать адрес кошелька", ex);
        }
    }
}
