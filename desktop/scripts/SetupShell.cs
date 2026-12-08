using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: AssemblyTitle("WorkFunny Desktop Setup")]
[assembly: AssemblyDescription("WorkFunny Desktop 安装向导")]
[assembly: AssemblyCompany("WorkFunny")]
[assembly: AssemblyProduct("WorkFunny Desktop")]
[assembly: AssemblyCopyright("Copyright © 2026 WorkFunny")]
[assembly: AssemblyVersion("3.2.10.0")]
[assembly: AssemblyFileVersion("3.2.10.0")]

namespace WorkFunny.SetupShell
{
    internal sealed class OnboardingTip
    {
        public string IndexLabel;
        public string Category;
        public string Title;
        public string Description;
    }

    internal static class Program
    {
        public const string TrailerMagic = "WFSFX320";
        private const string WebView2ClientGuid = "{F3017226-0D0A-4F14-9604-649B1B72B086}";
        private const string WebView2BootstrapperUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
        private const string WebView2BootstrapperFileName = "MicrosoftEdgeWebview2Setup.exe";
        private static readonly Version MinWebView2Version = new Version(126, 0, 0, 0);

        [STAThread]
        public static int Main(string[] args)
        {
            bool isSilent = false;
            string customSilentDir = null;
            string previewDir = null;
            bool verifyOnly = false;

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i] ?? string.Empty;
                    if (string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "-s", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase))
                    {
                        isSilent = true;
                    }
                    else if (a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase))
                    {
                        customSilentDir = a.Substring(3).Trim().Trim('"');
                    }
                    else if (string.Equals(a, "--verify-payload", StringComparison.OrdinalIgnoreCase))
                    {
                        verifyOnly = true;
                    }
                    else if (string.Equals(a, "--preview-screenshots", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        previewDir = args[i + 1];
                        i++;
                    }
                }
            }

            if (verifyOnly)
            {
                long offset;
                long length;
                string err;
                if (!TryReadPayloadTrailer(GetSelfExecutablePath(), out offset, out length, out err))
                {
                    Console.Error.WriteLine("PAYLOAD_INVALID: " + err);
                    return 2;
                }
                Console.WriteLine("PAYLOAD_OK:" + length);
                return 0;
            }

            if (isSilent)
            {
                return RunSilentInstall(customSilentDir);
            }

            Application app = new Application();
            SetupWindow win = new SetupWindow();

            if (!string.IsNullOrEmpty(previewDir))
            {
                win.RenderPreviewScreenshotsAndClose(previewDir);
                return 0;
            }

            app.Run(win);
            return 0;
        }

        public static string GetSelfExecutablePath()
        {
            return Process.GetCurrentProcess().MainModule.FileName;
        }

        public static bool TryReadPayloadTrailer(string exePath, out long offset, out long length, out string error)
        {
            offset = 0;
            length = 0;
            error = null;

            try
            {
                using (FileStream fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 24)
                    {
                        error = "安装包未包含完整数据段";
                        return false;
                    }

                    fs.Seek(-24, SeekOrigin.End);
                    byte[] trailer = new byte[24];
                    int read = 0;
                    while (read < 24)
                    {
                        int n = fs.Read(trailer, read, 24 - read);
                        if (n <= 0) break;
                        read += n;
                    }

                    string magic = Encoding.ASCII.GetString(trailer, 16, 8);
                    if (!string.Equals(magic, TrailerMagic, StringComparison.Ordinal))
                    {
                        error = "安装包签名尾部校验不一致";
                        return false;
                    }

                    offset = BitConverter.ToInt64(trailer, 0);
                    length = BitConverter.ToInt64(trailer, 8);
                    if (offset <= 0 || length <= 1024 || offset + length + 24 != fs.Length)
                    {
                        error = "安装包长度校验未通过";
                        return false;
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static void ExtractEmbeddedPayload(string selfExePath, long offset, long length, string destExePath, Action<double> onExtractFraction)
        {
            byte[] buffer = new byte[1024 * 1024];
            using (FileStream src = new FileStream(selfExePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (FileStream dst = new FileStream(destExePath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.Seek(offset, SeekOrigin.Begin);
                long remaining = length;
                long written = 0;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(buffer.Length, remaining);
                    int n = src.Read(buffer, 0, toRead);
                    if (n <= 0)
                    {
                        throw new EndOfStreamException("读取安装数据时意外中断");
                    }
                    dst.Write(buffer, 0, n);
                    remaining -= n;
                    written += n;
                    if (onExtractFraction != null)
                    {
                        onExtractFraction((double)written / (double)length);
                    }
                }
            }
        }

        private static int RunSilentInstall(string customDir)
        {
            string selfPath = GetSelfExecutablePath();
            long offset;
            long length;
            string err;
            if (!TryReadPayloadTrailer(selfPath, out offset, out length, out err))
            {
                return 3;
            }

            string tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wf-setup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            string coreExe = System.IO.Path.Combine(tempRoot, "WorkFunny-Core-Setup.exe");

            try
            {
                ExtractEmbeddedPayload(selfPath, offset, length, coreExe, null);
                string args = "/S";
                if (!string.IsNullOrEmpty(customDir))
                {
                    args = "/S /D=" + customDir;
                }

                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = coreExe,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = tempRoot
                };

                int exitCode;
                using (Process proc = Process.Start(psi))
                {
                    if (proc == null) return 4;
                    proc.WaitForExit();
                    exitCode = proc.ExitCode;
                }

                if (exitCode == 0)
                {
                    string resolvedDir = !string.IsNullOrEmpty(customDir)
                        ? customDir
                        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "WorkFunny");
                    EnsureWebView2Runtime(selfPath, resolvedDir, tempRoot, null);
                }

                return exitCode;
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        public static Version GetInstalledWebView2Version()
        {
            Version best = null;
            string[] subKeys = new string[]
            {
                @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\" + WebView2ClientGuid,
                @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" + WebView2ClientGuid
            };

            for (int i = 0; i < subKeys.Length; i++)
            {
                Version v = TryReadRegistryVersion(Registry.LocalMachine, subKeys[i]);
                if (v != null && (best == null || v > best))
                {
                    best = v;
                }
            }

            Version userVer = TryReadRegistryVersion(
                Registry.CurrentUser,
                @"Software\Microsoft\EdgeUpdate\Clients\" + WebView2ClientGuid);
            if (userVer != null && (best == null || userVer > best))
            {
                best = userVer;
            }

            return best;
        }

        private static Version TryReadRegistryVersion(RegistryKey root, string subKeyPath)
        {
            try
            {
                using (RegistryKey key = root.OpenSubKey(subKeyPath, false))
                {
                    if (key == null) return null;
                    object raw = key.GetValue("pv");
                    if (raw == null) return null;
                    string text = raw.ToString();
                    if (string.IsNullOrWhiteSpace(text)) return null;
                    Version parsed;
                    if (Version.TryParse(text.Trim(), out parsed) && parsed.Major > 0)
                    {
                        return parsed;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        public static bool IsWebView2VersionSufficient(Version installed)
        {
            return installed != null && installed >= MinWebView2Version;
        }

        public static bool EnsureWebView2Runtime(
            string selfExePath,
            string targetInstallDir,
            string tempRoot,
            Action<string, string> onStatus)
        {
            Version current = GetInstalledWebView2Version();
            if (IsWebView2VersionSufficient(current))
            {
                return true;
            }

            string actionLabel = current == null
                ? "正在安装 Microsoft Edge WebView2 运行时组件"
                : "正在升级 Microsoft Edge WebView2 运行时组件（当前 v" + current.ToString() + "）";

            if (onStatus != null)
            {
                onStatus(actionLabel, "首次配置系统浏览器内核，请稍候约 30-60 秒...");
            }

            string bootstrapperPath = null;
            try
            {
                string bundledInInstall = !string.IsNullOrEmpty(targetInstallDir)
                    ? System.IO.Path.Combine(targetInstallDir, "prereqs", WebView2BootstrapperFileName)
                    : null;
                string selfDir = !string.IsNullOrEmpty(selfExePath) ? System.IO.Path.GetDirectoryName(selfExePath) : null;
                string siblingPath = !string.IsNullOrEmpty(selfDir)
                    ? System.IO.Path.Combine(selfDir, WebView2BootstrapperFileName)
                    : null;

                if (!string.IsNullOrEmpty(bundledInInstall) && File.Exists(bundledInInstall))
                {
                    bootstrapperPath = bundledInInstall;
                }
                else if (!string.IsNullOrEmpty(siblingPath) && File.Exists(siblingPath))
                {
                    bootstrapperPath = siblingPath;
                }
                else
                {
                    string downloadedPath = System.IO.Path.Combine(tempRoot, WebView2BootstrapperFileName);
                    if (onStatus != null)
                    {
                        onStatus(actionLabel, "正在从微软官方获取 Evergreen WebView2 引导程序...");
                    }

                    if (TryDownloadFile(WebView2BootstrapperUrl, downloadedPath, 30000))
                    {
                        bootstrapperPath = downloadedPath;
                    }
                }

                if (string.IsNullOrEmpty(bootstrapperPath) || !File.Exists(bootstrapperPath))
                {
                    return false;
                }

                if (onStatus != null)
                {
                    onStatus(actionLabel, "正在静默部署 WebView2 运行时（需要联网下载组件）...");
                }

                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = bootstrapperPath,
                    Arguments = "/silent /install",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = tempRoot
                };

                using (Process proc = Process.Start(psi))
                {
                    if (proc == null) return false;
                    if (!proc.WaitForExit(300000))
                    {
                        try { proc.Kill(); } catch { }
                        return false;
                    }
                }

                Version after = GetInstalledWebView2Version();
                return IsWebView2VersionSufficient(after);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryDownloadFile(string url, string destinationPath, int timeoutMs)
        {
            try
            {
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                }
                catch
                {
                }

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.AllowAutoRedirect = true;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "WorkFunny-Setup/3.2";

                using (WebResponse resp = req.GetResponse())
                using (Stream inStream = resp.GetResponseStream())
                {
                    if (inStream == null) return false;
                    using (FileStream outStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        byte[] buf = new byte[65536];
                        int read;
                        while ((read = inStream.Read(buf, 0, buf.Length)) > 0)
                        {
                            outStream.Write(buf, 0, read);
                        }
                    }
                }

                FileInfo fi = new FileInfo(destinationPath);
                return fi.Exists && fi.Length > 100000;
            }
            catch
            {
                return false;
            }
        }

        public static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
            catch
            {
            }
        }
    }

    internal sealed class SetupWindow : Window
    {
        private static readonly FontFamily SansFont = new FontFamily("Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI");
        private static readonly FontFamily BodyFont = new FontFamily("Microsoft YaHei UI, Segoe UI");
        private static readonly FontFamily NumeralFont = new FontFamily("Segoe UI Light, Segoe UI, Microsoft YaHei UI");

        // Quiet Luxury Warm Alabaster, Linen Stone & Deep Celadon Jade Palette
        private static readonly Color ColStageAlabaster = Color.FromRgb(250, 249, 245); // #FAF9F5 Warm ivory canvas
        private static readonly Color ColSidebarLinen = Color.FromRgb(242, 239, 233);   // #F2EFE9 Soft warm stone
        private static readonly Color ColPorcelain = Color.FromRgb(255, 255, 255);      // #FFFFFF Pure card surface
        private static readonly Color ColRecessedStone = Color.FromRgb(244, 241, 235);  // #F4F1EB Subtle inset bar
        private static readonly Color ColHairline = Color.FromRgb(229, 224, 214);       // #E5E0D6 Delicate stone border
        private static readonly Color ColOuterFrame = Color.FromRgb(216, 211, 200);     // #D8D3C8 Window edge

        private static readonly Color ColInkPrimary = Color.FromRgb(25, 25, 23);        // #191917 Deep warm charcoal
        private static readonly Color ColInkSecondary = Color.FromRgb(98, 95, 89);      // #625F59 Calm editorial slate
        private static readonly Color ColInkMuted = Color.FromRgb(148, 143, 134);       // #948F86 Soft warm gray

        private static readonly Color ColJadeDeep = Color.FromRgb(27, 77, 62);          // #1B4D3E Imperial celadon pine
        private static readonly Color ColJadeButton = Color.FromRgb(24, 42, 35);        // #182A23 Architectural dark jade-ink
        private static readonly Color ColJadeButtonHover = Color.FromRgb(34, 59, 49);   // #223B31 Hover state
        private static readonly Color ColJadeTintBg = Color.FromRgb(233, 241, 237);     // #E9F1ED Soft celadon wash
        private static readonly Color ColJadeTintBorder = Color.FromRgb(203, 222, 213); // #CBDED5 Soft celadon hairline
        private static readonly Color ColTrackStone = Color.FromRgb(231, 227, 218);     // #E7E3DA Progress track

        private readonly OnboardingTip[] _tips = new OnboardingTip[]
        {
            new OnboardingTip
            {
                IndexLabel = "01 / 04",
                Category = "账户礼遇",
                Title = "登录即享新人体验额度，每日签到持续获赠",
                Description = "首次进入工作台后，点击左下角头像即可完成账号登录并领取 1,000 体验积分，亦可在个人中心使用卡密兑换。"
            },
            new OnboardingTip
            {
                IndexLabel = "02 / 04",
                Category = "轻量对话",
                Title = "无需绑定本地文件夹，随时开启临时会话",
                Description = "日常撰写方案、梳理思路或检索资料时，点击左侧栏顶部的「临时」按钮，即可进入免目录绑定的纯净对话。"
            },
            new OnboardingTip
            {
                IndexLabel = "03 / 04",
                Category = "本地交付",
                Title = "关联工作目录，直接处理工程源码与办公文档",
                Description = "打开任意本地文件夹后，助手可在本地直接检索与编辑代码、生成带公式的 Excel 表格、排版 Word 与演示文稿。"
            },
            new OnboardingTip
            {
                IndexLabel = "04 / 04",
                Category = "快捷交互",
                Title = "输入 @ 引用文件，敲 / 调用技能，Alt+Space 随手快问",
                Description = "对话输入框支持 Ctrl+V 直接粘贴截图提问；在任意桌面软件上方按下 Alt + Space 即可唤出轻量快问窗。"
            }
        };

        private string _installDir;
        private bool _isInstalling;
        private double _targetPercent;
        private double _displayedPercent;
        private int _activeTipIndex;

        private Border[] _stepCircles;
        private TextBlock[] _stepCircleTexts;
        private TextBlock[] _stepTitles;

        private Grid _welcomeView;
        private Grid _installingView;
        private Grid _readyView;

        private TextBlock _installPathText;
        private Button _closeBtn;
        private TextBlock _progressPercentText;
        private TextBlock _progressStageText;
        private TextBlock _progressSubText;
        private Border _progressBarTrack;
        private Border _progressBarFill;
        private TextBlock _tipBadgeText;
        private TextBlock _tipTitleText;
        private TextBlock _tipDescText;
        private Border[] _tipDotBorders;
        private TextBlock _errorBannerText;
        private Border _errorBanner;

        private DispatcherTimer _animTimer;
        private DispatcherTimer _tipTimer;

        public SetupWindow()
        {
            _installDir = ResolveDefaultInstallDir();

            Title = "WorkFunny 安装向导";
            Width = 980;
            Height = 628;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            ResizeMode = ResizeMode.NoResize;
            Background = Brushes.Transparent;
            FontFamily = BodyFont;
            SnapsToDevicePixels = true;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);

            ImageSource appIcon = LoadEmbeddedAppIcon();
            if (appIcon != null)
            {
                Icon = appIcon;
            }

            Content = BuildWindowRoot(appIcon);
            SetActiveStepVisual(0);
            ApplyTip(0);

            _animTimer = new DispatcherTimer(DispatcherPriority.Render);
            _animTimer.Interval = TimeSpan.FromMilliseconds(16);
            _animTimer.Tick += OnAnimTick;

            _tipTimer = new DispatcherTimer();
            _tipTimer.Interval = TimeSpan.FromSeconds(3.6);
            _tipTimer.Tick += delegate { ApplyTip((_activeTipIndex + 1) % _tips.Length); };
        }

        private static string ResolveDefaultInstallDir()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkFunny"))
                {
                    if (key != null)
                    {
                        string existing = key.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrWhiteSpace(existing))
                        {
                            return existing.Trim();
                        }
                    }
                }
            }
            catch
            {
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return System.IO.Path.Combine(localAppData, "Programs", "WorkFunny");
        }

        private static ImageSource LoadEmbeddedAppIcon()
        {
            try
            {
                Stream resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("app-icon.ico");
                if (resStream != null)
                {
                    IconBitmapDecoder decoder = new IconBitmapDecoder(
                        resStream,
                        BitmapCreateOptions.PreservePixelFormat,
                        BitmapCacheOption.OnLoad);
                    BitmapFrame best = null;
                    int bestWidth = 0;
                    for (int i = 0; i < decoder.Frames.Count; i++)
                    {
                        BitmapFrame f = decoder.Frames[i];
                        if (f.PixelWidth >= bestWidth)
                        {
                            bestWidth = f.PixelWidth;
                            best = f;
                        }
                    }
                    if (best != null)
                    {
                        best.Freeze();
                        return best;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private UIElement BuildWindowRoot(ImageSource appIcon)
        {
            Grid outerHost = new Grid { Margin = new Thickness(24) };

            Border shadowCaster = new Border
            {
                CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(ColStageAlabaster),
                Effect = new DropShadowEffect
                {
                    Color = Color.FromRgb(28, 26, 22),
                    BlurRadius = 36,
                    ShadowDepth = 10,
                    Opacity = 0.20
                }
            };
            outerHost.Children.Add(shadowCaster);

            Border cardFrame = new Border
            {
                CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(ColStageAlabaster),
                BorderBrush = new SolidColorBrush(ColOuterFrame),
                BorderThickness = new Thickness(1),
                ClipToBounds = true
            };

            Grid splitGrid = new Grid();
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(270) });
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            UIElement sidebar = BuildLeftAtelierRail(appIcon);
            Grid.SetColumn(sidebar, 0);
            splitGrid.Children.Add(sidebar);

            UIElement rightStage = BuildRightStage();
            Grid.SetColumn(rightStage, 1);
            splitGrid.Children.Add(rightStage);

            cardFrame.Child = splitGrid;
            outerHost.Children.Add(cardFrame);

            cardFrame.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ButtonState == MouseButtonState.Pressed)
                {
                    try { DragMove(); } catch { }
                }
            };

            return outerHost;
        }

        private UIElement BuildLeftAtelierRail(ImageSource appIcon)
        {
            Border sideBorder = new Border
            {
                Background = new SolidColorBrush(ColSidebarLinen),
                BorderBrush = new SolidColorBrush(ColHairline),
                BorderThickness = new Thickness(0, 0, 1, 0),
                CornerRadius = new CornerRadius(18, 0, 0, 18)
            };

            Grid contentGrid = new Grid
            {
                Margin = new Thickness(34, 44, 24, 38)
            };
            contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Brand Identity
            StackPanel logoRow = new StackPanel { Orientation = Orientation.Horizontal };
            Border iconTile = new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(ColPorcelain),
                BorderBrush = new SolidColorBrush(ColHairline),
                BorderThickness = new Thickness(1)
            };
            if (appIcon != null)
            {
                Image img = new Image
                {
                    Source = appIcon,
                    Width = 30,
                    Height = 30,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                iconTile.Child = img;
            }
            logoRow.Children.Add(iconTile);

            StackPanel brandTextStack = new StackPanel
            {
                Margin = new Thickness(13, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            brandTextStack.Children.Add(new TextBlock
            {
                Text = "WorkFunny",
                FontFamily = SansFont,
                FontSize = 18.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(ColInkPrimary)
            });
            brandTextStack.Children.Add(new TextBlock
            {
                Text = "Desktop  ·  Version 3.2",
                FontSize = 11.5,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = new SolidColorBrush(ColInkMuted)
            });
            logoRow.Children.Add(brandTextStack);
            Grid.SetRow(logoRow, 0);
            contentGrid.Children.Add(logoRow);

            // Minimal 3-Step Timeline
            StackPanel stepsStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center
            };

            string[] titles = new string[] { "安装准备", "配置环境", "准备就绪" };
            string[] subs = new string[] { "确认目录与空间", "释放独立运行组件", "入门指引与启动" };

            _stepCircles = new Border[3];
            _stepCircleTexts = new TextBlock[3];
            _stepTitles = new TextBlock[3];

            for (int i = 0; i < 3; i++)
            {
                Grid row = new Grid { Margin = new Thickness(0, i == 0 ? 0 : 28, 0, 0) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                TextBlock numTxt = new TextBlock
                {
                    Text = (i + 1).ToString(),
                    FontFamily = SansFont,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Border circle = new Border
                {
                    Width = 28,
                    Height = 28,
                    CornerRadius = new CornerRadius(14),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2, 0, 0),
                    BorderThickness = new Thickness(1),
                    Child = numTxt
                };
                _stepCircles[i] = circle;
                _stepCircleTexts[i] = numTxt;
                Grid.SetColumn(circle, 0);
                row.Children.Add(circle);

                StackPanel labelStack = new StackPanel { Margin = new Thickness(14, 0, 0, 0) };
                TextBlock stTitle = new TextBlock
                {
                    Text = titles[i],
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold
                };
                TextBlock stSub = new TextBlock
                {
                    Text = subs[i],
                    FontSize = 12,
                    Margin = new Thickness(0, 3, 0, 0),
                    Foreground = new SolidColorBrush(ColInkMuted)
                };
                _stepTitles[i] = stTitle;
                labelStack.Children.Add(stTitle);
                labelStack.Children.Add(stSub);
                Grid.SetColumn(labelStack, 1);
                row.Children.Add(labelStack);

                stepsStack.Children.Add(row);
            }

            Grid.SetRow(stepsStack, 1);
            contentGrid.Children.Add(stepsStack);

            // Quiet Provenance Footnote
            StackPanel foot = new StackPanel();
            Border divider = new Border
            {
                Height = 1,
                Margin = new Thickness(0, 0, 0, 16),
                Background = new SolidColorBrush(ColHairline)
            };
            foot.Children.Add(divider);
            foot.Children.Add(new TextBlock
            {
                Text = "独立桌面运行环境",
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = new SolidColorBrush(ColInkSecondary)
            });
            foot.Children.Add(new TextBlock
            {
                Text = "Windows 10 / 11  ·  约 257 MB",
                FontSize = 11.5,
                Margin = new Thickness(0, 4, 0, 0),
                Foreground = new SolidColorBrush(ColInkMuted)
            });
            Grid.SetRow(foot, 2);
            contentGrid.Children.Add(foot);

            sideBorder.Child = contentGrid;
            return sideBorder;
        }

        private UIElement BuildRightStage()
        {
            Grid rightRoot = new Grid();

            StackPanel winControls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 18, 20, 0)
            };
            Panel.SetZIndex(winControls, 10);

            Button minBtn = CreateWindowChromeButton("—");
            minBtn.Click += delegate { WindowState = WindowState.Minimized; };
            winControls.Children.Add(minBtn);

            _closeBtn = CreateWindowChromeButton("✕");
            _closeBtn.Margin = new Thickness(4, 0, 0, 0);
            _closeBtn.Click += delegate
            {
                if (_isInstalling) return;
                Close();
            };
            winControls.Children.Add(_closeBtn);
            rightRoot.Children.Add(winControls);

            Grid stageHost = new Grid
            {
                Margin = new Thickness(56, 48, 56, 44)
            };

            _welcomeView = BuildWelcomeView();
            _installingView = BuildInstallingView();
            _readyView = BuildReadyView();

            _installingView.Visibility = Visibility.Collapsed;
            _readyView.Visibility = Visibility.Collapsed;

            stageHost.Children.Add(_welcomeView);
            stageHost.Children.Add(_installingView);
            stageHost.Children.Add(_readyView);

            rightRoot.Children.Add(stageHost);
            return rightRoot;
        }

        private Grid BuildWelcomeView()
        {
            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            StackPanel hero = new StackPanel();
            hero.Children.Add(new TextBlock
            {
                Text = "安装向导",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(ColJadeDeep)
            });
            hero.Children.Add(new TextBlock
            {
                Text = "欢迎使用 WorkFunny",
                FontSize = 28,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 8, 0, 10),
                Foreground = new SolidColorBrush(ColInkPrimary)
            });
            hero.Children.Add(new TextBlock
            {
                Text = "将文档撰写、表格分析与工程研发融于一体的桌面工作台。内置完整独立运行环境，无需额外配置任何开发组件。",
                FontSize = 14,
                LineHeight = 23,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(ColInkSecondary)
            });
            Grid.SetRow(hero, 0);
            root.Children.Add(hero);

            StackPanel middle = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 16, 0, 16)
            };

            Grid featureGrid = new Grid();
            featureGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            featureGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            featureGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            featureGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            featureGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            UIElement c1 = BuildPorcelainFeatureCard("独立环境", "开箱即刻可用", "内置完整运行组件，不改动系统全局环境");
            UIElement c2 = BuildPorcelainFeatureCard("灵活协作", "轻聊与项目兼顾", "支持免目录临时对话，亦可关联本地文件夹");
            UIElement c3 = BuildPorcelainFeatureCard("新人礼遇", "登录获赠千点积分", "每日签到持续领额度，内置百余位行业专家");

            Grid.SetColumn(c1, 0);
            Grid.SetColumn(c2, 2);
            Grid.SetColumn(c3, 4);
            featureGrid.Children.Add(c1);
            featureGrid.Children.Add(c2);
            featureGrid.Children.Add(c3);
            middle.Children.Add(featureGrid);

            Border pathBar = new Border
            {
                Margin = new Thickness(0, 22, 0, 0),
                Padding = new Thickness(18, 13, 14, 13),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(ColRecessedStone),
                BorderBrush = new SolidColorBrush(ColHairline),
                BorderThickness = new Thickness(1)
            };
            Grid pathGrid = new Grid();
            pathGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pathGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel pathInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            pathInfo.Children.Add(new TextBlock
            {
                Text = "安装位置",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(ColInkMuted)
            });
            _installPathText = new TextBlock
            {
                Text = _installDir,
                FontFamily = SansFont,
                FontSize = 13,
                Margin = new Thickness(0, 3, 12, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = new SolidColorBrush(ColInkPrimary)
            };
            pathInfo.Children.Add(_installPathText);
            Grid.SetColumn(pathInfo, 0);
            pathGrid.Children.Add(pathInfo);

            Button browseBtn = CreatePorcelainSecondaryButton("更改位置", 88, 34);
            browseBtn.VerticalAlignment = VerticalAlignment.Center;
            browseBtn.Click += OnBrowseDirectoryClick;
            Grid.SetColumn(browseBtn, 1);
            pathGrid.Children.Add(browseBtn);

            pathBar.Child = pathGrid;
            middle.Children.Add(pathBar);

            _errorBannerText = new TextBlock
            {
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(153, 27, 27)),
                TextWrapping = TextWrapping.Wrap
            };
            _errorBanner = new Border
            {
                Margin = new Thickness(0, 12, 0, 0),
                Padding = new Thickness(14, 10, 14, 10),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromRgb(254, 242, 242)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(254, 202, 202)),
                BorderThickness = new Thickness(1),
                Visibility = Visibility.Collapsed,
                Child = _errorBannerText
            };
            middle.Children.Add(_errorBanner);

            Grid.SetRow(middle, 1);
            root.Children.Add(middle);

            Grid footer = new Grid();
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock spaceHint = new TextBlock
            {
                Text = "无需管理员权限  ·  自动创建桌面与开始菜单入口",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(ColInkMuted)
            };
            Grid.SetColumn(spaceHint, 0);
            footer.Children.Add(spaceHint);

            Button installBtn = CreatePrimaryAtelierButton("开始安装", 184, 46);
            installBtn.Click += delegate { StartInstallation(); };
            Grid.SetColumn(installBtn, 1);
            footer.Children.Add(installBtn);

            Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            return root;
        }

        private UIElement BuildPorcelainFeatureCard(string tag, string title, string desc)
        {
            Border card = new Border
            {
                Padding = new Thickness(18, 18, 18, 18),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(ColPorcelain),
                BorderBrush = new SolidColorBrush(ColHairline),
                BorderThickness = new Thickness(1)
            };

            StackPanel stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = tag,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(ColJadeDeep)
            });
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 7, 0, 5),
                Foreground = new SolidColorBrush(ColInkPrimary)
            });
            stack.Children.Add(new TextBlock
            {
                Text = desc,
                FontSize = 12.5,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(ColInkSecondary)
            });

            card.Child = stack;
            return card;
        }

        private Grid BuildInstallingView()
        {
            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            Grid headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel leftInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
            leftInfo.Children.Add(new TextBlock
            {
                Text = "正在配置工作环境",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(ColJadeDeep)
            });
            _progressStageText = new TextBlock
            {
                Text = "正在准备本地目录",
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 8, 16, 6),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = new SolidColorBrush(ColInkPrimary)
            };
            leftInfo.Children.Add(_progressStageText);
            _progressSubText = new TextBlock
            {
                Text = "已完成 0.0 MB  /  共 257.2 MB",
                FontSize = 13,
                Foreground = new SolidColorBrush(ColInkMuted)
            };
            leftInfo.Children.Add(_progressSubText);
            Grid.SetColumn(leftInfo, 0);
            headerGrid.Children.Add(leftInfo);

            _progressPercentText = new TextBlock
            {
                Text = "0%",
                FontFamily = NumeralFont,
                FontSize = 48,
                FontWeight = FontWeights.Light,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, -4),
                Foreground = new SolidColorBrush(ColInkPrimary)
            };
            Grid.SetColumn(_progressPercentText, 1);
            headerGrid.Children.Add(_progressPercentText);

            Grid.SetRow(headerGrid, 0);
            root.Children.Add(headerGrid);

            _progressBarTrack = new Border
            {
                Height = 6,
                Margin = new Thickness(0, 24, 0, 0),
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(ColTrackStone),
                ClipToBounds = true
            };
            _progressBarFill = new Border
            {
                Height = 6,
                Width = 0,
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(ColJadeDeep)
            };
            _progressBarTrack.Child = _progressBarFill;
            _progressBarTrack.SizeChanged += delegate { UpdateProgressBarWidth(); };
            Grid.SetRow(_progressBarTrack, 1);
            root.Children.Add(_progressBarTrack);

            Border tipCard = new Border
            {
                Margin = new Thickness(0, 32, 0, 20),
                Padding = new Thickness(30, 26, 30, 26),
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(14),
                Background = new SolidColorBrush(ColPorcelain),
                BorderBrush = new SolidColorBrush(ColHairline),
                BorderThickness = new Thickness(1)
            };

            StackPanel tipStack = new StackPanel();

            Grid tipTopRow = new Grid();
            tipTopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            tipTopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tipTopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Border tipPill = new Border
            {
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(ColJadeTintBg),
                BorderBrush = new SolidColorBrush(ColJadeTintBorder),
                BorderThickness = new Thickness(1)
            };
            _tipBadgeText = new TextBlock
            {
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = new SolidColorBrush(ColJadeDeep)
            };
            tipPill.Child = _tipBadgeText;
            Grid.SetColumn(tipPill, 0);
            tipTopRow.Children.Add(tipPill);

            StackPanel navRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            _tipDotBorders = new Border[_tips.Length];
            for (int i = 0; i < _tips.Length; i++)
            {
                int capturedIdx = i;
                Border dot = new Border
                {
                    Width = 18,
                    Height = 5,
                    CornerRadius = new CornerRadius(2.5),
                    Margin = new Thickness(i == 0 ? 0 : 6, 0, 0, 0),
                    Cursor = Cursors.Hand
                };
                dot.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    ApplyTip(capturedIdx);
                };
                _tipDotBorders[i] = dot;
                navRow.Children.Add(dot);
            }

            Button nextTipBtn = CreatePorcelainSecondaryButton("下一项", 68, 28);
            nextTipBtn.FontSize = 12;
            nextTipBtn.Margin = new Thickness(14, 0, 0, 0);
            nextTipBtn.Click += delegate
            {
                ApplyTip((_activeTipIndex + 1) % _tips.Length);
            };
            navRow.Children.Add(nextTipBtn);

            Grid.SetColumn(navRow, 2);
            tipTopRow.Children.Add(navRow);
            tipStack.Children.Add(tipTopRow);

            _tipTitleText = new TextBlock
            {
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 18, 0, 10),
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(ColInkPrimary)
            };
            tipStack.Children.Add(_tipTitleText);

            _tipDescText = new TextBlock
            {
                FontSize = 14,
                LineHeight = 23,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(ColInkSecondary)
            };
            tipStack.Children.Add(_tipDescText);

            tipCard.Child = tipStack;
            Grid.SetRow(tipCard, 2);
            root.Children.Add(tipCard);

            TextBlock bottomHint = new TextBlock
            {
                Text = "正在本机释放独立运行环境，无需联网下载额外依赖，完成后自动进入就绪页。",
                FontSize = 12.5,
                Foreground = new SolidColorBrush(ColInkMuted)
            };
            Grid.SetRow(bottomHint, 3);
            root.Children.Add(bottomHint);

            return root;
        }

        private Grid BuildReadyView()
        {
            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            StackPanel header = new StackPanel();
            StackPanel okRow = new StackPanel { Orientation = Orientation.Horizontal };
            Border checkBadge = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(ColJadeTintBg),
                BorderBrush = new SolidColorBrush(ColJadeTintBorder),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = "✓",
                    FontSize = 14,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(ColJadeDeep)
                }
            };
            okRow.Children.Add(checkBadge);
            okRow.Children.Add(new TextBlock
            {
                Text = "配置已完成",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
                Foreground = new SolidColorBrush(ColJadeDeep)
            });
            header.Children.Add(okRow);

            header.Children.Add(new TextBlock
            {
                Text = "WorkFunny 已准备就绪",
                FontSize = 28,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 12, 0, 8),
                Foreground = new SolidColorBrush(ColInkPrimary)
            });
            header.Children.Add(new TextBlock
            {
                Text = "进入工作台后，您可以通过以下四项常用方式开启高效工作：",
                FontSize = 14,
                Foreground = new SolidColorBrush(ColInkSecondary)
            });
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            Grid guideGrid = new Grid
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 18, 0, 18)
            };
            guideGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            guideGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            guideGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            guideGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            guideGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
            guideGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            UIElement g1 = BuildReadyGuideCard("01  ·  账户登录", "左下角头像登录", "领取千点新人积分，支持每日签到与卡密兑换");
            UIElement g2 = BuildReadyGuideCard("02  ·  临时对话", "点击左侧栏「临时」", "免绑定本地文件夹，随时开启纯净轻量对话");
            UIElement g3 = BuildReadyGuideCard("03  ·  引用与截图", "输入 @ / 敲 / / 粘贴图片", "快速引用本地文件、调用技能或粘贴截图提问");
            UIElement g4 = BuildReadyGuideCard("04  ·  全局快问", "按下 Alt + Space", "在任意桌面窗口上方随时唤出轻量悬浮快问");

            Grid.SetRow(g1, 0); Grid.SetColumn(g1, 0);
            Grid.SetRow(g2, 0); Grid.SetColumn(g2, 2);
            Grid.SetRow(g3, 2); Grid.SetColumn(g3, 0);
            Grid.SetRow(g4, 2); Grid.SetColumn(g4, 2);

            guideGrid.Children.Add(g1);
            guideGrid.Children.Add(g2);
            guideGrid.Children.Add(g3);
            guideGrid.Children.Add(g4);
            Grid.SetRow(guideGrid, 1);
            root.Children.Add(guideGrid);

            Grid footer = new Grid();
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock pathDone = new TextBlock
            {
                Text = "桌面快捷方式已就绪",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(ColInkMuted)
            };
            Grid.SetColumn(pathDone, 0);
            footer.Children.Add(pathDone);

            Button laterBtn = CreatePorcelainSecondaryButton("稍后打开", 104, 46);
            laterBtn.Margin = new Thickness(0, 0, 12, 0);
            laterBtn.Click += delegate { Close(); };
            Grid.SetColumn(laterBtn, 1);
            footer.Children.Add(laterBtn);

            Button launchBtn = CreatePrimaryAtelierButton("打开 WorkFunny", 196, 46);
            launchBtn.Click += delegate
            {
                LaunchInstalledApp();
                Close();
            };
            Grid.SetColumn(launchBtn, 2);
            footer.Children.Add(launchBtn);

            Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            return root;
        }

        private UIElement BuildReadyGuideCard(string tag, string title, string desc)
        {
            Border card = new Border
            {
                Padding = new Thickness(20, 17, 20, 17),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(ColPorcelain),
                BorderBrush = new SolidColorBrush(ColHairline),
                BorderThickness = new Thickness(1)
            };
            StackPanel stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = tag,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(ColJadeDeep)
            });
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 6, 0, 5),
                Foreground = new SolidColorBrush(ColInkPrimary)
            });
            stack.Children.Add(new TextBlock
            {
                Text = desc,
                FontSize = 12.5,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(ColInkSecondary)
            });
            card.Child = stack;
            return card;
        }

        private Button CreatePrimaryAtelierButton(string label, double width, double height)
        {
            Button btn = new Button
            {
                Content = label,
                Width = width,
                Height = height,
                Cursor = Cursors.Hand,
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(250, 249, 246)),
                Background = new SolidColorBrush(ColJadeButton),
                BorderThickness = new Thickness(0)
            };

            ControlTemplate tpl = new ControlTemplate(typeof(Button));
            FrameworkElementFactory bd = new FrameworkElementFactory(typeof(Border));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));

            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;

            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Button.BackgroundProperty, new SolidColorBrush(ColJadeButtonHover)));
            tpl.Triggers.Add(hover);

            Trigger pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.88));
            tpl.Triggers.Add(pressed);

            btn.Template = tpl;
            return btn;
        }

        private Button CreatePorcelainSecondaryButton(string label, double width, double height)
        {
            Button btn = new Button
            {
                Content = label,
                Width = width,
                Height = height,
                Cursor = Cursors.Hand,
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                Foreground = new SolidColorBrush(ColInkPrimary),
                Background = new SolidColorBrush(ColPorcelain),
                BorderBrush = new SolidColorBrush(ColOuterFrame),
                BorderThickness = new Thickness(1)
            };

            ControlTemplate tpl = new ControlTemplate(typeof(Button));
            FrameworkElementFactory bd = new FrameworkElementFactory(typeof(Border));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
            bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Button.BorderThicknessProperty));

            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;

            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Button.BackgroundProperty, new SolidColorBrush(ColRecessedStone)));
            hover.Setters.Add(new Setter(Button.BorderBrushProperty, new SolidColorBrush(ColInkMuted)));
            tpl.Triggers.Add(hover);

            btn.Template = tpl;
            return btn;
        }

        private Button CreateWindowChromeButton(string glyph)
        {
            Button btn = new Button
            {
                Content = glyph,
                Width = 32,
                Height = 32,
                Cursor = Cursors.Hand,
                FontSize = 13,
                Foreground = new SolidColorBrush(ColInkSecondary),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0)
            };

            ControlTemplate tpl = new ControlTemplate(typeof(Button));
            FrameworkElementFactory bd = new FrameworkElementFactory(typeof(Border));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));

            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;

            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Button.BackgroundProperty, new SolidColorBrush(Color.FromRgb(236, 233, 225))));
            hover.Setters.Add(new Setter(Button.ForegroundProperty, new SolidColorBrush(ColInkPrimary)));
            tpl.Triggers.Add(hover);

            btn.Template = tpl;
            return btn;
        }

        private void SetActiveStepVisual(int activeStep)
        {
            for (int i = 0; i < 3; i++)
            {
                bool isDone = i < activeStep;
                bool isCurrent = i == activeStep;

                if (isDone)
                {
                    _stepCircles[i].Background = new SolidColorBrush(ColJadeTintBg);
                    _stepCircles[i].BorderBrush = new SolidColorBrush(ColJadeTintBorder);
                    _stepCircleTexts[i].Text = "✓";
                    _stepCircleTexts[i].Foreground = new SolidColorBrush(ColJadeDeep);
                    _stepTitles[i].Foreground = new SolidColorBrush(ColInkSecondary);
                }
                else if (isCurrent)
                {
                    _stepCircles[i].Background = new SolidColorBrush(ColJadeDeep);
                    _stepCircles[i].BorderBrush = new SolidColorBrush(ColJadeDeep);
                    _stepCircleTexts[i].Text = (i + 1).ToString();
                    _stepCircleTexts[i].Foreground = new SolidColorBrush(Color.FromRgb(250, 249, 246));
                    _stepTitles[i].Foreground = new SolidColorBrush(ColInkPrimary);
                }
                else
                {
                    _stepCircles[i].Background = Brushes.Transparent;
                    _stepCircles[i].BorderBrush = new SolidColorBrush(ColOuterFrame);
                    _stepCircleTexts[i].Text = (i + 1).ToString();
                    _stepCircleTexts[i].Foreground = new SolidColorBrush(ColInkMuted);
                    _stepTitles[i].Foreground = new SolidColorBrush(ColInkMuted);
                }
            }
        }

        private void ApplyTip(int idx)
        {
            _activeTipIndex = idx;
            OnboardingTip tip = _tips[idx];
            _tipBadgeText.Text = string.Format("入门指引  {0}  ·  {1}", tip.IndexLabel, tip.Category);
            _tipTitleText.Text = tip.Title;
            _tipDescText.Text = tip.Description;

            for (int i = 0; i < _tipDotBorders.Length; i++)
            {
                bool active = i == idx;
                _tipDotBorders[i].Width = active ? 22 : 7;
                _tipDotBorders[i].Background = new SolidColorBrush(
                    active ? ColJadeDeep : Color.FromRgb(218, 213, 202));
            }
        }

        private void OnBrowseDirectoryClick(object sender, RoutedEventArgs e)
        {
            using (System.Windows.Forms.FolderBrowserDialog dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = "选择 WorkFunny 本地安装目录";
                dlg.SelectedPath = _installDir;
                dlg.ShowNewFolderButton = true;
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                {
                    string picked = dlg.SelectedPath.Trim();
                    string leaf = System.IO.Path.GetFileName(picked.TrimEnd('\\', '/'));
                    if (!string.Equals(leaf, "WorkFunny", StringComparison.OrdinalIgnoreCase))
                    {
                        picked = System.IO.Path.Combine(picked, "WorkFunny");
                    }
                    _installDir = picked;
                    _installPathText.Text = _installDir;
                }
            }
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            double diff = _targetPercent - _displayedPercent;
            if (Math.Abs(diff) < 0.15)
            {
                _displayedPercent = _targetPercent;
            }
            else
            {
                _displayedPercent += Math.Max(0.22, diff * 0.16);
            }

            int rounded = (int)Math.Round(Math.Min(100.0, Math.Max(0.0, _displayedPercent)));
            _progressPercentText.Text = rounded + "%";
            UpdateProgressBarWidth();
        }

        private void UpdateProgressBarWidth()
        {
            if (_progressBarTrack == null || _progressBarFill == null) return;
            double totalW = _progressBarTrack.ActualWidth;
            if (totalW <= 0) return;
            double frac = Math.Min(1.0, Math.Max(0.0, _displayedPercent / 100.0));
            _progressBarFill.Width = totalW * frac;
        }

        private void StartInstallation()
        {
            if (_isInstalling) return;

            string selfPath = Program.GetSelfExecutablePath();
            long offset;
            long length;
            string err;
            if (!Program.TryReadPayloadTrailer(selfPath, out offset, out length, out err))
            {
                _errorBannerText.Text = "安装包校验未通过：" + err + "，请重新从官网下载完整安装程序。";
                _errorBanner.Visibility = Visibility.Visible;
                return;
            }

            _errorBanner.Visibility = Visibility.Collapsed;
            _isInstalling = true;
            _closeBtn.Opacity = 0.35;

            _welcomeView.Visibility = Visibility.Collapsed;
            _installingView.Visibility = Visibility.Visible;
            SetActiveStepVisual(1);

            _displayedPercent = 1;
            _targetPercent = 3;
            _animTimer.Start();
            _tipTimer.Start();

            string targetInstallDir = _installDir;
            Task.Run(delegate
            {
                RunBackgroundExtraction(selfPath, offset, length, targetInstallDir);
            });
        }

        private void RunBackgroundExtraction(string selfPath, long offset, long length, string targetInstallDir)
        {
            string tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wf-setup-" + Guid.NewGuid().ToString("N"));
            string coreExe = System.IO.Path.Combine(tempRoot, "WorkFunny-Core-Setup.exe");
            string progFile = System.IO.Path.Combine(tempRoot, "progress.txt");

            try
            {
                Directory.CreateDirectory(tempRoot);

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    _progressStageText.Text = "正在校验并准备运行组件";
                    _progressSubText.Text = "完整性核验通过  ·  正在初始化安装目录";
                }));

                Program.ExtractEmbeddedPayload(selfPath, offset, length, coreExe, delegate(double frac)
                {
                    double mapped = 2.0 + frac * 6.0;
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (mapped > _targetPercent) _targetPercent = mapped;
                    }));
                });

                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = coreExe,
                    Arguments = "/S /D=" + targetInstallDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = tempRoot
                };
                psi.EnvironmentVariables["WF_PROGRESS_FILE"] = progFile;

                int procExitCode;
                using (Process proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        throw new InvalidOperationException("无法启动安装引擎");
                    }

                    while (!proc.WaitForExit(60))
                    {
                        PollProgressFile(progFile);
                    }

                    PollProgressFile(progFile);
                    procExitCode = proc.ExitCode;
                }

                if (procExitCode != 0)
                {
                    throw new InvalidOperationException("安装过程返回异常状态 (" + procExitCode + ")，请确认磁盘空间充足。");
                }

                // Auto-detect and install/upgrade Microsoft Edge WebView2 Runtime if missing or older than v126
                Program.EnsureWebView2Runtime(selfPath, targetInstallDir, tempRoot, delegate(string stage, string sub)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (_targetPercent < 96) _targetPercent = 96;
                        _progressStageText.Text = stage;
                        _progressSubText.Text = sub;
                    }));
                });

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    _targetPercent = 100;
                    _displayedPercent = 100;
                    _progressPercentText.Text = "100%";
                    UpdateProgressBarWidth();
                    _progressStageText.Text = "组件配置已完成";
                    _progressSubText.Text = "已完成运行环境检测与主程序安装";
                }));

                Thread.Sleep(360);

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    _isInstalling = false;
                    _closeBtn.Opacity = 1.0;
                    _animTimer.Stop();
                    _tipTimer.Stop();
                    _installingView.Visibility = Visibility.Collapsed;
                    _readyView.Visibility = Visibility.Visible;
                    SetActiveStepVisual(2);
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    _isInstalling = false;
                    _closeBtn.Opacity = 1.0;
                    _animTimer.Stop();
                    _tipTimer.Stop();
                    _installingView.Visibility = Visibility.Collapsed;
                    _welcomeView.Visibility = Visibility.Visible;
                    SetActiveStepVisual(0);
                    _errorBannerText.Text = "安装未能完成：" + ex.Message;
                    _errorBanner.Visibility = Visibility.Visible;
                }));
            }
            finally
            {
                Program.TryDeleteDirectory(tempRoot);
            }
        }

        private void PollProgressFile(string progFile)
        {
            try
            {
                if (!File.Exists(progFile)) return;
                string raw;
                using (FileStream fs = new FileStream(progFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader sr = new StreamReader(fs, Encoding.Unicode))
                {
                    raw = sr.ReadToEnd();
                }

                if (string.IsNullOrWhiteSpace(raw)) return;
                string[] parts = raw.Trim('\0', ' ', '\r', '\n').Split('|');
                if (parts.Length < 3) return;

                int pct;
                if (!int.TryParse(parts[0].Trim(), out pct)) return;
                string mbSpan = parts[1].Trim().Replace(" / ", " MB  /  共 ");
                string stageName = parts[2].Trim();

                double mappedPct = 8.0 + (Math.Min(100, Math.Max(0, pct)) * 0.92);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (mappedPct > _targetPercent)
                    {
                        _targetPercent = mappedPct;
                    }
                    _progressStageText.Text = "正在写入：" + stageName;
                    _progressSubText.Text = "已完成 " + mbSpan;
                }));
            }
            catch
            {
            }
        }

        private void LaunchInstalledApp()
        {
            try
            {
                string hostExe = System.IO.Path.Combine(_installDir, "WorkFunny.Host.exe");
                if (File.Exists(hostExe))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = hostExe,
                        WorkingDirectory = _installDir,
                        UseShellExecute = true
                    });
                }
            }
            catch
            {
            }
        }

        public void RenderPreviewScreenshotsAndClose(string outDir)
        {
            Directory.CreateDirectory(outDir);
            UIElement root = (UIElement)Content;
            Size size = new Size(980, 628);

            _welcomeView.Visibility = Visibility.Visible;
            _installingView.Visibility = Visibility.Collapsed;
            _readyView.Visibility = Visibility.Collapsed;
            SetActiveStepVisual(0);
            CaptureElementToPng(root, size, System.IO.Path.Combine(outDir, "quiet-luxury-1-welcome.png"));

            _welcomeView.Visibility = Visibility.Collapsed;
            _installingView.Visibility = Visibility.Visible;
            _readyView.Visibility = Visibility.Collapsed;
            SetActiveStepVisual(1);
            _displayedPercent = 64;
            _targetPercent = 64;
            _progressPercentText.Text = "64%";
            _progressStageText.Text = "正在写入：代码编辑器与工作台组件";
            _progressSubText.Text = "已完成 164.6 MB  /  共 257.2 MB";
            ApplyTip(1);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            UpdateProgressBarWidth();
            CaptureElementToPng(root, size, System.IO.Path.Combine(outDir, "quiet-luxury-2-installing.png"));

            _welcomeView.Visibility = Visibility.Collapsed;
            _installingView.Visibility = Visibility.Collapsed;
            _readyView.Visibility = Visibility.Visible;
            SetActiveStepVisual(2);
            CaptureElementToPng(root, size, System.IO.Path.Combine(outDir, "quiet-luxury-3-ready.png"));
        }

        private static void CaptureElementToPng(UIElement element, Size size, string filePath)
        {
            element.Measure(size);
            element.Arrange(new Rect(size));
            element.UpdateLayout();

            int pxW = (int)Math.Round(size.Width * 1.5);
            int pxH = (int)Math.Round(size.Height * 1.5);
            RenderTargetBitmap rtb = new RenderTargetBitmap(pxW, pxH, 144, 144, PixelFormats.Pbgra32);
            rtb.Render(element);

            PngBitmapEncoder enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (FileStream fs = new FileStream(filePath, FileMode.Create, FileAccess.Write))
            {
                enc.Save(fs);
            }
        }
    }
}
