using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskWidgets.Services;
using DesktopBox;
using Markdig;
using Microsoft.Web.WebView2.Core;
using DrawingColor = System.Drawing.Color;
using DrawingIcon = System.Drawing.Icon;
using DrawingPoint = System.Drawing.Point;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using Microsoft.Win32;
using WpfButton = System.Windows.Controls.Button;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WinForms = System.Windows.Forms;

namespace DeskWidgets;

public partial class MainWindow
{
    // ----- 邮件（IMAP/SMTP，默认 mail.scu.edu.cn） -----

    private void ReloadMailAccount()
    {
        var previous = _mail.Account;
        _mail.Reload();
        var current = _mail.Account;
        if (current == previous)
            return;

        var draft = (To: MailTo.Text, Subject: MailSubject.Text, Body: MailBody.Text);
        if (draft.To.Length > 0 || draft.Subject.Length > 0 || draft.Body.Length > 0)
            _mailDrafts[previous] = draft;
        else
            _mailDrafts.Remove(previous);

        _mailDrafts.Remove(current, out var saved);
        MailTo.Text = saved.To ?? "";
        MailSubject.Text = saved.Subject ?? "";
        MailBody.Text = saved.Body ?? "";
        ResetMailMessages();
        if (_mailView == MailView.Read)
            ShowMailView(MailView.List);
        SetMailStatus(null);
    }

    private void ResetMailMessages()
    {
        _mailCache.Clear();
        _mailCacheInbox = null;
        _mailCacheAtUtc = DateTime.MinValue;
        _mailCurrent = null;
        MailList.Children.Clear();
        MailReadSubject.Text = "";
        MailReadMeta.Text = "";
        MailReadBody.Text = "";
        MailReadAttachments.Children.Clear();
        ClearMailHtmlView();
        UpdateMailBadges(0);
    }

    private void InvalidateMailSelection(MailMessageKey key, MailSelectionExpiredException error)
    {
        if (_mailCacheInbox == key.Inbox || _mailCurrent?.Key.Inbox == key.Inbox)
        {
            ResetMailMessages();
            ShowMailView(MailView.List);
        }
        SetMailStatus(error.Message);
    }

    private async Task EnterMailTabAsync()
    {
        ReloadMailAccount();
        if (!_mail.Config.IsConfigured)
        {
            ShowMailView(MailView.Settings);
            LoadMailSettingsForm();
            SetMailStatus("先填写川大邮箱账号（默认 mail.scu.edu.cn）");
            return;
        }
        ShowMailView(MailView.List);
        // 有缓存先秒开，过期再后台拉；无缓存才阻塞拉取
        await ReloadMailInboxAsync(force: false);
    }

    private void SetMailStatus(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            MailStatus.Text = "";
            MailStatus.Visibility = Visibility.Collapsed;
            return;
        }
        MailStatus.Text = text;
        MailStatus.Visibility = Visibility.Visible;
    }

    private void ShowMailView(MailView view)
    {
        var wasWide = _mailView is MailView.Read or MailView.Compose;
        var willWide = view is MailView.Read or MailView.Compose;
        if (_mailView == MailView.Read && view != MailView.Read)
            ClearMailHtmlView();
        _mailView = view;
        MailListHost.Visibility = view == MailView.List ? Visibility.Visible : Visibility.Collapsed;
        MailReadHost.Visibility = view == MailView.Read ? Visibility.Visible : Visibility.Collapsed;
        MailComposeHost.Visibility = view == MailView.Compose ? Visibility.Visible : Visibility.Collapsed;
        MailSettingsHost.Visibility = view == MailView.Settings ? Visibility.Visible : Visibility.Collapsed;
        BtnMailRefresh.Visibility = view == MailView.List ? Visibility.Visible : Visibility.Collapsed;

        void Paint(Border b, TextBlock t, bool on)
        {
            var accent = (MediaBrush)FindResource("Accent");
            var muted = (MediaBrush)FindResource("Muted");
            var fg = (MediaBrush)FindResource("Fg");
            b.BorderBrush = on ? accent : MediaBrushes.Transparent;
            t.Foreground = on ? fg : muted;
            t.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
        Paint(MailTabInbox, MailTabInboxText, view is MailView.List or MailView.Read);
        Paint(MailTabCompose, MailTabComposeText, view == MailView.Compose);
        Paint(MailTabSettings, MailTabSettingsText, view == MailView.Settings);
        UpdateMailSettingsTabVisibility();

        if (view == MailView.Compose)
            UpdateMailComposeHints();

        if (_expanded) PlaceExpanded();

        // 宽→窄时鼠标常还在「原加宽区域」，会被当成离开；先锁自动隐藏
        if (wasWide && !willWide && _expanded && !_pinned)
        {
            _dock.BeginAwaitEnter();
        }
    }

    private void MailTabInbox_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_mail.Config.IsConfigured)
        {
            ShowMailView(MailView.Settings);
            LoadMailSettingsForm();
            SetMailStatus("请先配置邮箱");
            return;
        }
        ShowMailView(MailView.List);
        _ = ReloadMailInboxAsync(force: false);
    }

    private void MailTabCompose_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_mail.Config.IsConfigured)
        {
            ShowMailView(MailView.Settings);
            LoadMailSettingsForm();
            SetMailStatus("发送前请先配置邮箱");
            return;
        }
        _mailCurrent = null;
        MailTo.Text = "";
        MailSubject.Text = "";
        MailBody.Text = "";
        ShowMailView(MailView.Compose);
        SetMailStatus($"发件人 {_mail.Config.Email}");
        UpdateMailComposeHints();
        MailTo.Focus();
    }

    private void MailTabSettings_Click(object sender, MouseButtonEventArgs e)
    {
        ShowMailView(MailView.Settings);
        LoadMailSettingsForm();
        SetMailStatus(null);
    }

    /// <summary>已配置邮箱后隐藏「设置」页签，改由托盘菜单进入。</summary>
    private void UpdateMailSettingsTabVisibility()
    {
        var showTab = !_mail.Config.IsConfigured || _mailView == MailView.Settings;
        MailTabSettings.Visibility = showTab ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenMailSettingsFromTray()
    {
        ReloadMailAccount();
        ExpandFromTray();
        if (!FlushNoteSave()) return;
        RefreshNoteChipTitlesIfNeeded();
        ExitTodoEditMode();
        _tab = TabMode.Mail;
        StyleTabs();
        ShowMailView(MailView.Settings);
        LoadMailSettingsForm();
        SetMailStatus(null);
        // 托盘进入设置时强制显示页签，方便看到当前位置
        MailTabSettings.Visibility = Visibility.Visible;
    }

    private void MailComposeField_TextChanged(object sender, TextChangedEventArgs e)
        => UpdateMailComposeHints();

    private void UpdateMailComposeHints()
    {
        MailToHint.Visibility = string.IsNullOrEmpty(MailTo.Text) ? Visibility.Visible : Visibility.Collapsed;
        MailSubjectHint.Visibility = string.IsNullOrEmpty(MailSubject.Text) ? Visibility.Visible : Visibility.Collapsed;
        MailBodyHint.Visibility = string.IsNullOrEmpty(MailBody.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MailBody_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            BtnMailSend_Click(sender, new RoutedEventArgs());
        }
    }

    private void LoadMailSettingsForm()
    {
        var c = _mail.Config;
        MailCfgEmail.Text = c.Email;
        MailCfgDisplayName.Text = c.DisplayName;
        MailCfgImapHost.Text = string.IsNullOrWhiteSpace(c.ImapHost) ? "mail.scu.edu.cn" : c.ImapHost;
        MailCfgImapPort.Text = c.ImapPort <= 0 ? "993" : c.ImapPort.ToString();
        MailCfgSmtpHost.Text = string.IsNullOrWhiteSpace(c.SmtpHost) ? "mail.scu.edu.cn" : c.SmtpHost;
        MailCfgSmtpPort.Text = c.SmtpPort <= 0 ? "465" : c.SmtpPort.ToString();
        MailCfgAutoLoadImages.IsChecked = c.AutoLoadExternalImages;
        MailCfgPassword.Password = ""; // 不回填明文
    }

    private void MailCfgAutoLoadImages_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var cfg = MailAccountConfig.Load(throwOnError: true);
            cfg.AutoLoadExternalImages = MailCfgAutoLoadImages.IsChecked == true;
            cfg.Save();
            ReloadMailAccount();
            SetMailStatus(null);
        }
        catch (Exception ex)
        {
            MailCfgAutoLoadImages.IsChecked = _mail.Config.AutoLoadExternalImages;
            SetMailStatus("图片加载设置未保存 · " + ShortErr(ex));
        }
    }

    private async void BtnMailSaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_mailBusy) return;
        var email = MailCfgEmail.Text.Trim();
        if (string.IsNullOrEmpty(email) || !email.Contains('@'))
        {
            SetMailStatus("请填写完整邮箱，例如 name@scu.edu.cn");
            return;
        }
        if (string.IsNullOrEmpty(MailCfgPassword.Password) &&
            (!string.Equals(email, _mail.Config.Email, StringComparison.OrdinalIgnoreCase) ||
             string.IsNullOrEmpty(_mail.Config.PasswordProtected)))
        {
            SetMailStatus("请填写邮箱密码");
            return;
        }

        var cfg = MailAccountConfig.Load();
        cfg.Email = email;
        cfg.DisplayName = MailCfgDisplayName.Text.Trim();
        cfg.ImapHost = string.IsNullOrWhiteSpace(MailCfgImapHost.Text) ? "mail.scu.edu.cn" : MailCfgImapHost.Text.Trim();
        cfg.SmtpHost = string.IsNullOrWhiteSpace(MailCfgSmtpHost.Text) ? "mail.scu.edu.cn" : MailCfgSmtpHost.Text.Trim();
        if (!int.TryParse(MailCfgImapPort.Text.Trim(), out var imapPort)) imapPort = 993;
        if (!int.TryParse(MailCfgSmtpPort.Text.Trim(), out var smtpPort)) smtpPort = 465;
        cfg.ImapPort = imapPort;
        cfg.SmtpPort = smtpPort;
        cfg.ImapSsl = imapPort == 993;
        cfg.SmtpSsl = smtpPort is 465 or 994;
        _mailBusy = true;
        MailCfgAutoLoadImages.IsEnabled = false;
        var saved = false;
        SetMailStatus("正在测试 IMAP / SMTP…");
        try
        {
            if (!string.IsNullOrEmpty(MailCfgPassword.Password))
                cfg.SetPassword(MailCfgPassword.Password);
            await _mail.TestAsync(cfg);
            cfg.Save();
            saved = true;
            ReloadMailAccount();
            SetMailStatus("连接成功，已保存");
            MailCfgPassword.Password = "";
            ShowMailView(MailView.List);
            UpdateMailSettingsTabVisibility();
        }
        catch (Exception ex)
        {
            SetMailStatus("连接失败：" + ShortErr(ex));
        }
        finally
        {
            MailCfgAutoLoadImages.IsEnabled = true;
            _mailBusy = false;
        }

        if (saved && _mailView == MailView.List)
            await ReloadMailInboxAsync(force: true);
    }

    private async void BtnMailRefresh_Click(object sender, RoutedEventArgs e)
        => await ReloadMailInboxAsync(force: true);

    private async Task ReloadMailInboxAsync(bool force)
    {
        if (_mailBusy) return;
        ReloadMailAccount();
        var account = _mail.Account;
        if (!_mail.Config.IsConfigured)
        {
            ShowMailView(MailView.Settings);
            LoadMailSettingsForm();
            return;
        }

        var hasCache = _mailCacheInbox?.Account == account;
        var cacheFresh = hasCache && DateTime.UtcNow - _mailCacheAtUtc < MailCacheTtl;

        // 有缓存：立刻渲染；未强制且未过期则不再联网
        if (hasCache)
        {
            RenderMailList(_mailCache);
            SetMailStatus(FormatMailListStatus(_mailCache, fromCache: true));
            if (!force && cacheFresh)
            {
                _ = PollMailUnreadAsync(silent: true);
                return;
            }
        }

        if (!force && cacheFresh) return;

        _mailBusy = true;
        if (_mailCache.Count == 0)
            SetMailStatus("正在拉取收件箱…");
        else
            SetMailStatus(FormatMailListStatus(_mailCache, fromCache: true) + " · 更新中…");

        try
        {
            var snapshot = await _mail.ListInboxAsync(40);
            ReloadMailAccount();
            if (snapshot.Identity.Account != _mail.Account)
                return;

            if (_mailCacheInbox is { } previous && previous != snapshot.Identity)
                ResetMailMessages();

            _mailCacheInbox = snapshot.Identity;
            _mailCache = snapshot.Messages.ToList();
            _mailCacheAtUtc = DateTime.UtcNow;
            RenderMailList(_mailCache);
            SetMailStatus(FormatMailListStatus(_mailCache, fromCache: false));
            _ = PollMailUnreadAsync(silent: true);
        }
        catch (Exception ex)
        {
            if (account != _mail.Account)
                return;
            if (_mailCacheInbox?.Account == account)
                SetMailStatus("更新失败，仍显示缓存 · " + ShortErr(ex));
            else
            {
                SetMailStatus("拉取失败：" + ShortErr(ex));
                MailList.Children.Clear();
                MailList.Children.Add(new TextBlock
                {
                    Text = "无法连接邮箱。可到「设置」检查账号，或点刷新重试。",
                    Foreground = (MediaBrush)FindResource("Muted"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(12, 24, 12, 24),
                });
            }
        }
        finally { _mailBusy = false; }
    }

    private static string FormatMailListStatus(IReadOnlyList<MailMessageSummary> items, bool fromCache)
    {
        var unread = items.Count(m => !m.IsRead);
        var head = fromCache ? "缓存" : "最新";
        return unread > 0
            ? $"{head} · {items.Count} 封 · 未读 {unread}"
            : $"{head} · {items.Count} 封";
    }

    private void RenderMailList(IReadOnlyList<MailMessageSummary> items)
    {
        MailList.Children.Clear();
        if (items.Count == 0)
        {
            MailList.Children.Add(new Grid
            {
                MinHeight = 120,
                Children =
                {
                    new TextBlock
                    {
                        Text = "收件箱是空的",
                        Foreground = (MediaBrush)FindResource("Muted"),
                        FontSize = 12.5,
                        HorizontalAlignment = WpfHorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            });
            return;
        }
        foreach (var m in items)
            MailList.Children.Add(BuildMailRow(m));
    }

    private async Task PollMailUnreadAsync(bool silent)
    {
        try
        {
            ReloadMailAccount();
            if (!_mail.Config.IsConfigured)
            {
                UpdateMailBadges(0);
                return;
            }
            var account = _mail.Account;
            var n = await _mail.CountUnreadAsync();
            if (_mail.Account != account)
                return;

            UpdateMailBadges(n);
            if (!silent && _tab == TabMode.Mail && _mailView == MailView.List)
                SetMailStatus($"未读 {n} 封");
        }
        catch
        {
            if (!silent) SetMailStatus("未读数刷新失败");
        }
    }

    private void UpdateMailBadges(int unread)
    {
        _mailUnread = Math.Max(0, unread);
        var text = _mailUnread.ToString();
        var show = _mailUnread > 0 ? Visibility.Visible : Visibility.Collapsed;

        MailTabBadgeText.Text = text;
        MailTabBadge.Visibility = show;
        MailInboxBadgeText.Text = text;
        MailInboxBadge.Visibility = show;

        if (_tray != null)
            _tray.Text = _mailUnread > 0
                ? $"工作区 · 未读 {_mailUnread}"
                : "工作区";
    }

    private UIElement BuildMailRow(MailMessageSummary m)
    {
        var muted = (MediaBrush)FindResource("Muted");
        var fg = (MediaBrush)FindResource("Fg");
        var hover = (MediaBrush)FindResource("Hover");
        var line = (MediaBrush)FindResource("Line");
        var accent = (MediaBrush)FindResource("Accent");
        var unreadBg = (MediaBrush)FindResource("AccentSoft");
        var readMeta = FreezeBrush(MediaColor.FromRgb(0x5C, 0x5C, 0x5C));
        MediaBrush idleBg = m.IsRead ? MediaBrushes.Transparent : unreadBg;

        var row = new Border
        {
            Background = idleBg,
            BorderBrush = line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Cursor = WpfCursors.Hand,
            Tag = m,
        };
        row.MouseEnter += (_, _) => row.Background = hover;
        row.MouseLeave += (_, _) => row.Background = idleBg;
        row.MouseLeftButtonUp += async (_, _) =>
        {
            if (row.Tag is MailMessageSummary s)
                await OpenMailAsync(s.Key);
        };

        var stack = new StackPanel { Margin = new Thickness(10, 10, 8, 10) };
        stack.Children.Add(new TextBlock
        {
            Text = m.Subject,
            FontSize = m.IsRead ? 12.5 : 13.5,
            FontWeight = m.IsRead ? FontWeights.Normal : FontWeights.Bold,
            Foreground = m.IsRead ? muted : fg,
            TextWrapping = TextWrapping.Wrap,
        });
        var meta = m.From;
        if (m.Received != null)
            meta += " · " + m.Received.Value.ToLocalTime().ToString("MM-dd HH:mm");
        stack.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 11,
            Foreground = m.IsRead ? readMeta : muted,
            Margin = new Thickness(0, 3, 0, 0),
        });
        if (!string.IsNullOrWhiteSpace(m.Preview))
        {
            stack.Children.Add(new TextBlock
            {
                Text = m.Preview,
                FontSize = 11.5,
                Foreground = m.IsRead ? readMeta : muted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            });
        }

        var mark = new Border
        {
            Width = 3,
            Background = m.IsRead ? MediaBrushes.Transparent : accent,
            Margin = new Thickness(0, 8, 0, 8),
        };
        var body = new DockPanel();
        DockPanel.SetDock(mark, Dock.Left);
        body.Children.Add(mark);
        body.Children.Add(stack);
        row.Child = body;
        return row;
    }

    private async Task OpenMailAsync(MailMessageKey key)
    {
        if (_mailBusy) return;
        ReloadMailAccount();
        if (_mailCacheInbox != key.Inbox || _mail.Account != key.Inbox.Account)
        {
            InvalidateMailSelection(key, new MailSelectionExpiredException());
            return;
        }

        _mailBusy = true;
        SetMailStatus("正在打开…");
        try
        {
            var detail = await _mail.GetMessageAsync(key);
            ReloadMailAccount();
            if (_mail.Account != key.Inbox.Account || _mailCacheInbox != key.Inbox)
                return;

            _mailCurrent = detail;
            MailReadSubject.Text = detail.Subject;
            var meta = $"发件人 {detail.From}";
            if (!string.IsNullOrEmpty(detail.To)) meta += $"\n收件人 {detail.To}";
            if (detail.Received != null)
                meta += $"\n时间 {detail.Received.Value.ToLocalTime():yyyy-MM-dd HH:mm}";
            MailReadMeta.Text = meta;
            RenderMailAttachments(detail);
            ShowMailView(MailView.Read);
            SetMailStatus(detail.Attachments.Count > 0 ? $"附件 {detail.Attachments.Count} 个" : null);
            await ShowMailBodyAsync(detail, _mail.Config.AutoLoadExternalImages);
            // 缓存里标已读，避免返回列表又整页重拉
            for (var i = 0; i < _mailCache.Count; i++)
            {
                if (_mailCache[i].Key != key) continue;
                var old = _mailCache[i];
                if (!old.IsRead)
                {
                    _mailCache[i] = old with { IsRead = true };
                    if (_mailUnread > 0) UpdateMailBadges(_mailUnread - 1);
                }
                break;
            }
            _ = PollMailUnreadAsync(silent: true);
        }
        catch (MailSelectionExpiredException ex)
        {
            InvalidateMailSelection(key, ex);
        }
        catch (Exception ex)
        {
            SetMailStatus("打开失败：" + ShortErr(ex));
        }
        finally { _mailBusy = false; }
    }

    private void RenderMailAttachments(MailMessageDetail detail)
    {
        MailReadAttachments.Children.Clear();
        if (detail.Attachments.Count == 0) return;

        MailReadAttachments.Children.Add(new TextBlock
        {
            Text = $"附件（{detail.Attachments.Count}）",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 0, 6),
        });

        var muted = (MediaBrush)FindResource("Muted");
        foreach (var att in detail.Attachments)
        {
            var row = new Border
            {
                Background = new SolidColorBrush(MediaColor.FromArgb(0x14, 0x00, 0x78, 0xD4)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6),
                HorizontalAlignment = WpfHorizontalAlignment.Stretch,
            };

            // DockPanel 避开 Grid * 列在无限宽测量下变成 0 宽的问题
            var dock = new DockPanel { LastChildFill = true };
            var saveBtn = new WpfButton
            {
                Content = "保存",
                Style = (Style)FindResource("WhiteBtn"),
                Tag = att,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            saveBtn.Click += async (_, _) =>
            {
                if (saveBtn.Tag is not MailAttachmentInfo info) return;
                await DownloadMailAttachmentAsync(detail.Key, info);
            };
            DockPanel.SetDock(saveBtn, Dock.Right);
            dock.Children.Add(saveBtn);

            var sizeText = att.Size > 0 ? FormatBytes(att.Size) : (string.IsNullOrEmpty(att.ContentType) ? "" : att.ContentType);
            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(att.FileName) ? "未命名附件" : att.FileName,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Top,
            });
            if (!string.IsNullOrEmpty(sizeText))
            {
                left.Children.Add(new TextBlock
                {
                    Text = sizeText,
                    FontSize = 11,
                    Foreground = muted,
                    Margin = new Thickness(0, 2, 0, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                });
            }
            dock.Children.Add(left);
            row.Child = dock;
            MailReadAttachments.Children.Add(row);
        }
    }

    private async Task DownloadMailAttachmentAsync(MailMessageKey key, MailAttachmentInfo att)
    {
        if (_mailBusy) return;
        ReloadMailAccount();
        if (_mailCurrent?.Key != key || _mail.Account != key.Inbox.Account)
        {
            InvalidateMailSelection(key, new MailSelectionExpiredException());
            return;
        }

        var safeName = SanitizeFileName(att.FileName);
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = safeName,
            Title = "保存附件",
            Filter = "所有文件|*.*",
        };

        _mailBusy = true;
        try
        {
            if (dlg.ShowDialog(this) != true) return;
            ReloadMailAccount();
            SetMailStatus("正在下载 " + safeName + "…");
            var originMarked = await _mail.SaveAttachmentAsync(key, att.Index, dlg.FileName);
            if (_mail.Account == key.Inbox.Account)
            {
                var note = originMarked ? "" : "（目标位置不支持来源标记）";
                SetMailStatus("已保存" + note + "：" + dlg.FileName);
            }
        }
        catch (MailSelectionExpiredException ex)
        {
            InvalidateMailSelection(key, ex);
        }
        catch (Exception ex)
        {
            SetMailStatus("下载失败：" + ShortErr(ex));
        }
        finally { _mailBusy = false; }
    }

    private static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "attachment";
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "attachment" : cleaned;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        return (bytes / (1024.0 * 1024.0)).ToString("0.##") + " MB";
    }

    private async Task ShowMailBodyAsync(MailMessageDetail detail, bool allowExternalImages)
    {
        BtnMailLoadImages.Visibility = Visibility.Collapsed;
        var html = detail.BodyHtml;
        if (!string.IsNullOrEmpty(html))
        {
            try
            {
                await EnsureMailHtmlAsync();
                if (_mailView != MailView.Read || !ReferenceEquals(_mailCurrent, detail))
                    return;

                NavigateMailHtml(WrapMailHtml(html), allowExternalImages);
                MailReadHtml.Visibility = Visibility.Visible;
                MailReadPlainHost.Visibility = Visibility.Collapsed;
                BtnMailLoadImages.Visibility = !allowExternalImages && HasExternalMailImages(html)
                    ? Visibility.Visible : Visibility.Collapsed;
                // WebView2 加载后常把窗口撑宽，再锁回窄栏
                if (_expanded) PlaceExpanded();
                return;
            }
            catch (Exception ex)
            {
                // 未装 WebView2 Runtime 等：退回纯文本
                SetMailStatus("HTML 预览不可用，已显示纯文本 · " + ShortErr(ex));
            }
        }

        ClearMailHtmlView();
        MailReadHtml.Visibility = Visibility.Collapsed;
        MailReadPlainHost.Visibility = Visibility.Visible;
        MailReadBody.Text = string.IsNullOrWhiteSpace(detail.BodyText) ? "（无正文）" : detail.BodyText;
    }

    private async void BtnMailLoadImages_Click(object sender, RoutedEventArgs e)
    {
        if (_mailView == MailView.Read && _mailCurrent is { } detail)
            await ShowMailBodyAsync(detail, allowExternalImages: true);
    }

    private static bool HasExternalMailImages(string html) =>
        Regex.IsMatch(html,
            """
            <(?:img|source)\b[^<>]*?\s(?:src|srcset)\s*=\s*["']?\s*(?:https?:)?//
            |<(?:img|source)\b[^<>]*?\ssrcset\s*=\s*["'][^"'<>]*?,\s+(?:https?:)?//
            |\b(?:background\s*=\s*|url\(\s*)["']?(?:https?:)?//
            """,
            RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant);

    private async Task EnsureMailHtmlAsync()
    {
        if (_mailHtmlReady && MailReadHtml.CoreWebView2 != null) return;
        await MailReadHtml.EnsureCoreWebView2Async();
        if (MailReadHtml.CoreWebView2 == null)
            throw new InvalidOperationException("WebView2 初始化失败");

        var core = MailReadHtml.CoreWebView2;
        var settings = core.Settings;
        settings.IsStatusBarEnabled = false;
        settings.AreDefaultContextMenusEnabled = true;
        settings.AreDevToolsEnabled = false;
        settings.IsZoomControlEnabled = true;
        settings.IsScriptEnabled = false;
        settings.IsWebMessageEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;

        if (!_mailHtmlHooksBound)
        {
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.Document);
            core.WebResourceRequested += MailHtml_WebResourceRequested;
            core.NavigationStarting += MailHtml_NavigationStarting;
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += MailHtml_NewWindowRequested;
            _mailHtmlHooksBound = true;
        }
        _mailHtmlReady = true;
    }

    private const string MailPreviewHost = "desk-widgets-mail.invalid";
    private sealed record MailPreview(string Url, byte[] Html, bool AllowExternalImages);
    private MailPreview? _mailPreview;

    private void MailHtml_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (sender is not CoreWebView2 core)
            return;

        var uri = e.Request.Uri;
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || uri == "about:blank")
            return;

        if (_mailPreview is { } preview)
        {
            if (e.ResourceContext == CoreWebView2WebResourceContext.Document && uri == preview.Url &&
                e.Request.Method == "GET")
            {
                var imageSources = preview.AllowExternalImages ? "data: https: http:" : "data:";
                var headers = "Content-Type: text/html; charset=utf-8\r\n" +
                    "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\n" +
                    $"Content-Security-Policy: default-src 'none'; img-src {imageSources}; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";
                e.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(preview.Html, writable: false), 200, "OK", headers);
                return;
            }

            if (preview.AllowExternalImages && e.ResourceContext == CoreWebView2WebResourceContext.Image &&
                e.Request.Method == "GET" && IsHttpOrHttps(uri) && !IsMailPreviewAddress(uri))
                return;
        }

        e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
    }

    private void NavigateMailHtml(string html, bool allowExternalImages)
    {
        // 通过内存响应交付正文，避免 NavigateToString 的 2 MB 限制。
        var preview = new MailPreview($"http://{MailPreviewHost}/{Guid.NewGuid():N}",
            Encoding.UTF8.GetBytes(html), allowExternalImages);
        _mailPreview = preview;
        try
        {
            var core = MailReadHtml.CoreWebView2;
            core.Resume();
            core.Navigate(preview.Url);
        }
        catch
        {
            _mailPreview = null;
            throw;
        }
    }

    private void MailHtml_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (e.Uri == "about:blank" ||
            (!e.IsRedirected && e.Uri == _mailPreview?.Url))
            return;

        e.Cancel = true;
        if (e.IsUserInitiated && !e.IsRedirected && !IsMailPreviewAddress(e.Uri))
            OpenExternalUrl(e.Uri);
    }

    private static void MailHtml_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.IsUserInitiated && !IsMailPreviewAddress(e.Uri))
            OpenExternalUrl(e.Uri);
    }

    private static bool IsMailPreviewAddress(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var address) &&
        string.Equals(address.Host, MailPreviewHost, StringComparison.OrdinalIgnoreCase);

    private static void OpenExternalUrl(string? uri)
    {
        if (!IsSafeExternalUri(uri)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true });
        }
        catch { /* 系统打不开就算了 */ }
    }

    /// <summary>仅允许 http/https/mailto，拒绝 file: 与自定义协议进 ShellExecute。</summary>
    private static bool IsSafeExternalUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return false;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u)) return false;
        return u.Scheme is "http" or "https" or "mailto";
    }

    private static bool IsHttpOrHttps(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return false;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u)) return false;
        return u.Scheme is "http" or "https";
    }

    private static string WrapMailHtml(string bodyHtml)
    {
        // 强制铺满阅读区宽度，禁止左右滑动（覆盖邮件里写死的 600/700px）
        const string headBits = """
            <meta charset="utf-8"/>
            <meta name="viewport" content="width=device-width,initial-scale=1"/>
            <style>
            html,body{margin:0!important;padding:0!important;width:100%!important;max-width:100%!important;overflow-x:hidden!important;background:#fff;color:#1c1b1f;}
            body{font-family:"Segoe UI","Microsoft YaHei UI",sans-serif;font-size:14px;line-height:1.55;padding:4px 2px 16px!important;word-wrap:break-word;overflow-wrap:anywhere;box-sizing:border-box;}
            *,*::before,*::after{box-sizing:border-box;max-width:100%!important;}
            *{-webkit-user-select:text!important;user-select:text!important;}
            img,video,iframe,svg{max-width:100%!important;height:auto!important;}
            table{width:100%!important;max-width:100%!important;table-layout:fixed!important;}
            td,th{word-wrap:break-word!important;overflow-wrap:anywhere!important;}
            pre,code{white-space:pre-wrap!important;word-break:break-word!important;}
            a{color:#0078D4;}
            </style>
            """;

        return "<!DOCTYPE html><html><head>" + headBits + "</head><body>" + bodyHtml + "</body></html>";
    }

    private void ClearMailHtmlView()
    {
        _mailPreview = null;
        BtnMailLoadImages.Visibility = Visibility.Collapsed;
        try
        {
            if (_mailHtmlReady)
                MailReadHtml.CoreWebView2?.Navigate("about:blank");
        }
        catch (InvalidOperationException) { /* 浏览器已经关闭 */ }
        catch (COMException) { /* 浏览器进程已经退出 */ }
    }

    private void BtnMailCopyBody_Click(object sender, RoutedEventArgs e)
    {
        var text = "";
        if (_mailCurrent != null)
        {
            text = !string.IsNullOrWhiteSpace(_mailCurrent.BodyText)
                ? _mailCurrent.BodyText
                : StripMailHtmlApprox(_mailCurrent.BodyHtml);
        }
        if (string.IsNullOrWhiteSpace(text)
            && MailReadPlainHost.Visibility == Visibility.Visible)
            text = MailReadBody.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            SetMailStatus("没有可复制的正文");
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(text.Trim());
            SetMailStatus("正文已复制");
        }
        catch (Exception ex)
        {
            SetMailStatus("复制失败 · " + ShortErr(ex));
        }
    }

    private static string StripMailHtmlApprox(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var t = System.Net.WebUtility.HtmlDecode(html);
        t = System.Text.RegularExpressions.Regex.Replace(t, "<[^>]+>", " ");
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\s+", " ").Trim();
        return t;
    }

    private void BtnMailBack_Click(object sender, RoutedEventArgs e)
    {
        // 返回只渲染缓存；ShowMailView 会处理宽→窄后的误收起
        ShowMailView(MailView.List);
        if (_mailCache.Count > 0)
        {
            RenderMailList(_mailCache);
            SetMailStatus(FormatMailListStatus(_mailCache, fromCache: true));
        }
        else
            _ = ReloadMailInboxAsync(force: false);
    }

    private async void BtnMailJunk_Click(object sender, RoutedEventArgs e)
    {
        if (_mailBusy) return;
        ReloadMailAccount();
        if (_mailCurrent is not { } detail) return;
        var wasUnread = _mailCache.FirstOrDefault(m => m.Key == detail.Key) is { IsRead: false };

        _mailBusy = true;
        SetMailStatus("正在移到垃圾邮件…");
        try
        {
            await _mail.MarkAsJunkAsync(detail.Key);
            ReloadMailAccount();
            if (_mail.Account != detail.Key.Inbox.Account)
                return;
            _mailCache.RemoveAll(m => m.Key == detail.Key);
            _mailCurrent = null;
            if (wasUnread && _mailUnread > 0)
                UpdateMailBadges(_mailUnread - 1);
            ShowMailView(MailView.List);
            RenderMailList(_mailCache);
            SetMailStatus("已标记为垃圾邮件");
            _ = PollMailUnreadAsync(silent: true);
        }
        catch (MailSelectionExpiredException ex)
        {
            InvalidateMailSelection(detail.Key, ex);
        }
        catch (Exception ex)
        {
            SetMailStatus("标记垃圾失败：" + ShortErr(ex));
        }
        finally { _mailBusy = false; }
    }

    private void BtnMailReply_Click(object sender, RoutedEventArgs e)
    {
        ReloadMailAccount();
        if (_mailCurrent == null) return;
        var addr = _mailCurrent.FromAddress;
        if (string.IsNullOrEmpty(addr)) addr = _mailCurrent.From;
        MailTo.Text = addr;
        var sub = _mailCurrent.Subject;
        MailSubject.Text = sub.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? sub : "Re: " + sub;
        MailBody.Text = "\n\n----- 原文 -----\n" + _mailCurrent.BodyText;
        ShowMailView(MailView.Compose);
        SetMailStatus("回复 · " + _mail.Config.Email);
        UpdateMailComposeHints();
        MailBody.Focus();
        MailBody.CaretIndex = 0;
    }

    private async void BtnMailSend_Click(object sender, RoutedEventArgs e)
    {
        if (_mailBusy) return;
        ReloadMailAccount();
        var account = _mail.Account;
        if (string.IsNullOrWhiteSpace(MailTo.Text))
        {
            SetMailStatus("请填写收件人");
            MailTo.Focus();
            return;
        }
        _mailBusy = true;
        SetMailStatus("正在发送…");
        try
        {
            var to = MailTo.Text;
            var subject = MailSubject.Text;
            var body = MailBody.Text;
            await _mail.SendAsync(to, subject, body);
            ReloadMailAccount();
            if (_mail.Account != account)
                return;
            MailTo.Text = "";
            MailSubject.Text = "";
            MailBody.Text = "";
            ShowMailView(MailView.List);
            SetMailStatus("已发送");
            await ReloadMailInboxAsync(force: true);
        }
        catch (Exception ex)
        {
            SetMailStatus("发送失败：" + ShortErr(ex));
        }
        finally { _mailBusy = false; }
    }

    private static string ShortErr(Exception ex)
    {
        var msg = ex.Message;
        if (msg.Length > 120) msg = msg[..120] + "…";
        return msg;
    }

    private void StyleTabs()
    {
        void Paint(Border border, TextBlock text, bool on)
        {
            var accent = (MediaBrush)FindResource("Accent");
            var muted = (MediaBrush)FindResource("Muted");
            var fg = (MediaBrush)FindResource("Fg");
            border.BorderBrush = on ? accent : MediaBrushes.Transparent;
            text.Foreground = on ? fg : muted;
            text.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }

        Paint(TabNoteBorder, TabNoteText, _tab == TabMode.Note);
        Paint(TabTodoBorder, TabTodoText, _tab == TabMode.Todo);
        Paint(TabMailBorder, TabMailText, _tab == TabMode.Mail);
        Paint(TabCyberBorder, TabCyberText, _tab == TabMode.Cyber);
        Paint(TabWereadBorder, TabWereadText, _tab == TabMode.Read);
        Paint(TabAgentBorder, TabAgentText, _tab == TabMode.Agent);
        Paint(TabFileBorder, TabFileText, _tab == TabMode.File);

        var leaveWeread = WereadPanel.Visibility == Visibility.Visible && _tab != TabMode.Read;
        var leaveCyber = CyberNewsPanel.Visibility == Visibility.Visible && _tab != TabMode.Cyber;

        NotePanel.Visibility = _tab == TabMode.Note ? Visibility.Visible : Visibility.Collapsed;
        TodoPanel.Visibility = _tab == TabMode.Todo ? Visibility.Visible : Visibility.Collapsed;
        MailPanel.Visibility = _tab == TabMode.Mail ? Visibility.Visible : Visibility.Collapsed;
        CyberNewsPanel.Visibility = _tab == TabMode.Cyber ? Visibility.Visible : Visibility.Collapsed;
        WereadPanel.Visibility = _tab == TabMode.Read ? Visibility.Visible : Visibility.Collapsed;
        AgentPanel.Visibility = _tab == TabMode.Agent ? Visibility.Visible : Visibility.Collapsed;
        FilePanel.Visibility = _tab == TabMode.File ? Visibility.Visible : Visibility.Collapsed;
        // 日历只在「待办事项」显示
        CalendarHost.Visibility = _tab == TabMode.Todo ? Visibility.Visible : Visibility.Collapsed;
        ScheduleInactiveWebViews(leaveCyber, leaveWeread);
        if (_expanded) PlaceExpanded();
    }

    /// <summary>释放空闲阅读器，保留 WebView2 登录目录。</summary>
    private void UnloadWereadWeb()
    {
        if (_wereadWeb is not null)
        {
            try
            {
                WereadWebHost.Children.Remove(_wereadWeb);
                _wereadWeb.Dispose();
            }
            catch { /* ignore */ }
            _wereadWeb = null;
        }

        _wereadWebReady = false;
        _wereadWebInit = null;
        _wereadNavigated = false;
        WereadHint.Text = "再次进入时加载微信读书。";
        WereadHint.Visibility = Visibility.Visible;
    }

}
