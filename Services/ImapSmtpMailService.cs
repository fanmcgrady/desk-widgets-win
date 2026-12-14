using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace DeskWidgets.Services;

public readonly record struct MailAccountIdentity(string Email, string ImapHost, int ImapPort, bool ImapSsl)
{
    internal static MailAccountIdentity From(MailAccountConfig config) =>
        new(config.Email?.Trim() ?? "", config.ImapHost?.Trim().ToUpperInvariant() ?? "", config.ImapPort, config.ImapSsl);
}

public readonly record struct MailInboxIdentity(MailAccountIdentity Account, string FolderName, uint UidValidity);
public readonly record struct MailMessageKey(MailInboxIdentity Inbox, UniqueId Uid);
public sealed record MailInboxSnapshot(MailInboxIdentity Identity, IReadOnlyList<MailMessageSummary> Messages);

public sealed class MailSelectionExpiredException : InvalidOperationException
{
    internal MailSelectionExpiredException() : base("邮箱或收件箱已变化，请刷新收件箱后重新选择邮件。") { }
}

public sealed record MailMessageSummary
{
    public required MailMessageKey Key { get; init; }
    public string Subject { get; init; } = "";
    public string From { get; init; } = "";
    public string Preview { get; init; } = "";
    public DateTimeOffset? Received { get; init; }
    public bool IsRead { get; init; }
}

public sealed class MailAttachmentInfo
{
    public int Index { get; init; }
    public string FileName { get; init; } = "附件";
    public long Size { get; init; }
    public string ContentType { get; init; } = "";
}

public sealed class MailMessageDetail
{
    public required MailMessageKey Key { get; init; }
    public string Subject { get; init; } = "";
    public string From { get; init; } = "";
    public string FromAddress { get; init; } = "";
    public string To { get; init; } = "";
    public string BodyText { get; init; } = "";
    /// <summary>原始 HTML（已把 cid 图转成 data URI），供 WebView 渲染；无 HTML 时为空。</summary>
    public string BodyHtml { get; init; } = "";
    public DateTimeOffset? Received { get; init; }
    public IReadOnlyList<MailAttachmentInfo> Attachments { get; init; } = Array.Empty<MailAttachmentInfo>();
}

public sealed class ImapSmtpMailService
{
    private MailAccountConfig _cfg;

    public ImapSmtpMailService() => _cfg = MailAccountConfig.Load();

    public MailAccountConfig Config => _cfg;
    public MailAccountIdentity Account => MailAccountIdentity.From(_cfg);
    public void Reload() => _cfg = MailAccountConfig.Load();

    public async Task<MailInboxSnapshot> ListInboxAsync(int top = 40, CancellationToken ct = default)
    {
        var config = _cfg;
        EnsureConfigured(config);
        using var client = await ConnectImapAsync(config, ct).ConfigureAwait(false);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);

        var identity = IdentifyInbox(config, inbox);
        if (identity.UidValidity == 0) throw new MailSelectionExpiredException();

        // 只拉信封 + 预览，避免每封都 GetMessage（川大邮箱会很慢）
        var uids = await inbox.SearchAsync(SearchQuery.All, ct).ConfigureAwait(false);
        if (uids.Count == 0)
        {
            await client.DisconnectAsync(true, ct).ConfigureAwait(false);
            return new MailInboxSnapshot(identity, Array.Empty<MailMessageSummary>());
        }

        var take = uids.Count <= top
            ? uids.Reverse().ToList()
            : uids.Skip(uids.Count - top).Reverse().ToList();

        // 只拉信封，列表秒开；点开后再下正文
        var fetched = await inbox.FetchAsync(
            take,
            MessageSummaryItems.UniqueId
            | MessageSummaryItems.Envelope
            | MessageSummaryItems.Flags
            | MessageSummaryItems.InternalDate,
            ct).ConfigureAwait(false);

        var byUid = fetched.ToDictionary(x => x.UniqueId);
        var summaries = new List<MailMessageSummary>(take.Count);
        foreach (var uid in take)
        {
            if (!byUid.TryGetValue(uid, out var s)) continue;
            var subject = s.Envelope?.Subject;
            summaries.Add(new MailMessageSummary
            {
                Key = new MailMessageKey(identity, uid),
                Subject = string.IsNullOrWhiteSpace(subject) ? "(无主题)" : subject.Trim(),
                From = FormatMailbox(s.Envelope?.From?.Mailboxes.FirstOrDefault()),
                Preview = "",
                Received = s.InternalDate ?? s.Envelope?.Date,
                IsRead = s.Flags?.HasFlag(MessageFlags.Seen) == true,
            });
        }

        await client.DisconnectAsync(true, ct).ConfigureAwait(false);
        return new MailInboxSnapshot(identity, summaries);
    }

    public async Task<MailMessageDetail> GetMessageAsync(MailMessageKey key, CancellationToken ct = default)
    {
        var config = RequireAccount(key);
        using var client = await ConnectImapAsync(config, ct).ConfigureAwait(false);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false);
        RequireInbox(key, IdentifyInbox(config, inbox));
        var msg = await inbox.GetMessageAsync(key.Uid, ct).ConfigureAwait(false);
        RequireInbox(key, IdentifyInbox(config, inbox));
        try { await inbox.AddFlagsAsync(key.Uid, MessageFlags.Seen, true, ct).ConfigureAwait(false); }
        catch { /* 部分服务器标记已读会失败，忽略 */ }

        var fromMb = msg.From.Mailboxes.FirstOrDefault();
        var htmlRaw = msg.HtmlBody ?? "";
        var bodyHtml = string.IsNullOrWhiteSpace(htmlRaw) ? "" : InlineCidImages(msg, htmlRaw);

        // 纯文本用于回复引用；无纯文本时从 HTML 抽一层
        var body = CleanBodyText(msg.TextBody);
        if (string.IsNullOrWhiteSpace(body))
            body = StripHtml(htmlRaw);

        var attachments = ListAttachments(msg);
        var detail = new MailMessageDetail
        {
            Key = key,
            Subject = string.IsNullOrWhiteSpace(msg.Subject) ? "(无主题)" : msg.Subject.Trim(),
            From = FormatMailbox(fromMb),
            FromAddress = fromMb?.Address ?? "",
            To = string.Join(", ", msg.To.Mailboxes.Select(FormatMailbox)),
            BodyText = body?.Trim() ?? "",
            BodyHtml = bodyHtml,
            Received = msg.Date,
            Attachments = attachments,
        };

        await client.DisconnectAsync(true, ct).ConfigureAwait(false);
        return detail;
    }

    public async Task<bool> SaveAttachmentAsync(MailMessageKey key, int attachmentIndex, string savePath, CancellationToken ct = default)
    {
        var config = RequireAccount(key);
        using var client = await ConnectImapAsync(config, ct).ConfigureAwait(false);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
        RequireInbox(key, IdentifyInbox(config, inbox));
        var msg = await inbox.GetMessageAsync(key.Uid, ct).ConfigureAwait(false);
        RequireInbox(key, IdentifyInbox(config, inbox));
        var parts = CollectAttachmentParts(msg);
        if (attachmentIndex < 0 || attachmentIndex >= parts.Count)
            throw new InvalidOperationException("附件不存在或已失效。");

        var content = parts[attachmentIndex].Content
            ?? throw new InvalidOperationException("附件内容为空。");
        await client.DisconnectAsync(true, ct).ConfigureAwait(false);
        return await SaveAttachmentFileAsync(savePath, content.DecodeToAsync, ct).ConfigureAwait(false);
    }

    private static async Task<bool> SaveAttachmentFileAsync(string savePath, Func<Stream, CancellationToken, Task> write,
        CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(savePath))!;
        var temporaryPath = Path.Combine(directory, $".desk-widgets-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await write(stream, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            var originMarked = await MarkAttachmentOriginAsync(temporaryPath, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporaryPath, savePath, overwrite: true);
            return originMarked;
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { /* 保留原始保存错误。 */ }
            catch (UnauthorizedAccessException) { /* 保留原始保存错误。 */ }
        }
    }

    private static async Task<bool> MarkAttachmentOriginAsync(string path, CancellationToken ct)
    {
        try
        {
            await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n",
                Encoding.ASCII, ct).ConfigureAwait(false);
            return true;
        }
        catch (NotSupportedException) { return false; }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 1 or 50 or 87 or 123)
        {
            // 部分移动磁盘及网络共享不支持备用数据流。
            return false;
        }
    }

    public async Task MarkAsJunkAsync(MailMessageKey key, CancellationToken ct = default)
    {
        var config = RequireAccount(key);
        using var client = await ConnectImapAsync(config, ct).ConfigureAwait(false);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false);
        RequireInbox(key, IdentifyInbox(config, inbox));

        var junk = await ResolveJunkFolderAsync(client, ct).ConfigureAwait(false);
        RequireSafeJunkMove(client.Capabilities, inbox.FullName, junk);
        RequireInbox(key, IdentifyInbox(config, inbox));
        await inbox.MoveToAsync(key.Uid, junk!, ct).ConfigureAwait(false);

        await client.DisconnectAsync(true, ct).ConfigureAwait(false);
    }

    private static void RequireSafeJunkMove(ImapCapabilities capabilities, string inboxName, IMailFolder? junk)
    {
        // MailKit 在缺少 MOVE 时会回退为复制和删除，缺少 UIDPLUS 时会改用邮件序号移动。
        const ImapCapabilities required = ImapCapabilities.Move | ImapCapabilities.UidPlus;
        if ((capabilities & required) != required)
            throw new NotSupportedException("邮箱服务器不支持按 UID 安全移动邮件，原邮件已保留。");

        if (junk == null || !junk.Exists || (junk.Attributes & (FolderAttributes.NoSelect | FolderAttributes.Trash)) != 0 ||
            string.Equals(junk.FullName, inboxName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("找不到可用的垃圾邮件文件夹，原邮件已保留。");
    }

    private MailAccountConfig RequireAccount(MailMessageKey key)
    {
        var config = _cfg;
        if (MailAccountIdentity.From(config) != key.Inbox.Account)
            throw new MailSelectionExpiredException();
        EnsureConfigured(config);
        return config;
    }

    private static MailInboxIdentity IdentifyInbox(MailAccountConfig config, IMailFolder folder) =>
        new(MailAccountIdentity.From(config), folder.FullName, folder.UidValidity);

    private static void RequireInbox(MailMessageKey key, MailInboxIdentity current)
    {
        if (current.UidValidity == 0 || key.Inbox != current)
            throw new MailSelectionExpiredException();
    }

    private static async Task<IMailFolder?> ResolveJunkFolderAsync(ImapClient client, CancellationToken ct)
    {
        try
        {
            var special = client.GetFolder(SpecialFolder.Junk);
            if (special != null) return special;
        }
        catch (NotSupportedException)
        {
            /* 服务器未声明 SPECIAL-USE \Junk */
        }

        // 常见中英文垃圾箱名（川大 Coremail 等多用「垃圾邮件」）
        string[] names =
        [
            "垃圾邮件", "Junk", "Spam", "Junk E-mail", "Bulk Mail", "Junk Email",
        ];

        if (client.PersonalNamespaces.Count == 0)
            return null;

        try
        {
            var personal = client.GetFolder(client.PersonalNamespaces[0]);
            foreach (var name in names)
            {
                try
                {
                    var f = await personal.GetSubfolderAsync(name, ct).ConfigureAwait(false);
                    if (f != null) return f;
                }
                catch (FolderNotFoundException)
                {
                    /* 没有该子文件夹 */
                }
            }

            // 再扫一层子文件夹名（大小写不敏感）
            foreach (var sub in await personal.GetSubfoldersAsync(false, ct).ConfigureAwait(false))
            {
                var n = sub.Name ?? "";
                if (names.Any(x => n.Equals(x, StringComparison.OrdinalIgnoreCase)))
                    return sub;
            }
        }
        catch (FolderNotFoundException)
        {
            /* 没有可用的垃圾邮件文件夹。 */
        }

        return null;
    }

    private static IReadOnlyList<MailAttachmentInfo> ListAttachments(MimeMessage msg)
    {
        var parts = CollectAttachmentParts(msg);
        var list = new List<MailAttachmentInfo>(parts.Count);
        for (var i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            var name = p.FileName;
            if (string.IsNullOrWhiteSpace(name))
                name = $"attachment-{i + 1}";
            long size = 0;
            try
            {
                // 优先 ContentDisposition 声明的大小
                if (p.ContentDisposition?.Size != null)
                    size = p.ContentDisposition.Size.Value;
            }
            catch { /* ignore */ }
            list.Add(new MailAttachmentInfo
            {
                Index = i,
                FileName = name,
                Size = size,
                ContentType = p.ContentType?.MimeType ?? "",
            });
        }
        return list;
    }

    private static List<MimePart> CollectAttachmentParts(MimeMessage msg)
    {
        var parts = new List<MimePart>();
        var seen = new HashSet<MimePart>();

        void TryAdd(MimePart? part)
        {
            if (part == null || !seen.Add(part)) return;
            var isTextBody = part.ContentType.IsMimeType("text", "plain")
                             || part.ContentType.IsMimeType("text", "html");
            if (isTextBody && !part.IsAttachment) return;

            if (part.IsAttachment
                || !string.IsNullOrWhiteSpace(part.FileName)
                || part.ContentDisposition?.Disposition == ContentDisposition.Attachment
                || (!isTextBody && part.ContentType.MediaType.Equals("application", StringComparison.OrdinalIgnoreCase)))
            {
                parts.Add(part);
            }
        }

        foreach (var part in msg.BodyParts.OfType<MimePart>())
            TryAdd(part);

        // MimeKit 的 Attachments 覆盖部分仅声明在该集合里的附件
        foreach (var ent in msg.Attachments.OfType<MimePart>())
            TryAdd(ent);

        return parts;
    }

    public async Task SendAsync(string to, string subject, string body, CancellationToken ct = default)
    {
        var config = _cfg;
        EnsureConfigured(config);
        var addresses = SplitAddresses(to);
        if (addresses.Count == 0)
            throw new InvalidOperationException("请填写收件人邮箱。");

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(
            string.IsNullOrWhiteSpace(config.DisplayName) ? config.Email : config.DisplayName,
            config.Email.Trim()));
        foreach (var a in addresses)
            message.To.Add(MailboxAddress.Parse(a));
        message.Subject = subject ?? "";
        message.Body = new TextPart("plain")
        {
            Text = body ?? "",
        };

        using var smtp = new SmtpClient();
        await ConnectSmtpAsync(smtp, config, ct).ConfigureAwait(false);
        await smtp.SendAsync(message, ct).ConfigureAwait(false);
        await smtp.DisconnectAsync(true, ct).ConfigureAwait(false);
    }

    /// <summary>未读封数（IMAP SEARCH UNSEEN），供角标轮询。</summary>
    public async Task<int> CountUnreadAsync(CancellationToken ct = default)
    {
        var config = _cfg;
        EnsureConfigured(config);
        using var client = await ConnectImapAsync(config, ct).ConfigureAwait(false);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
        var unseen = await inbox.SearchAsync(SearchQuery.NotSeen, ct).ConfigureAwait(false);
        await client.DisconnectAsync(true, ct).ConfigureAwait(false);
        return unseen.Count;
    }

    public Task TestAsync(CancellationToken ct = default) => TestAsync(_cfg, ct);

    public async Task TestAsync(MailAccountConfig config, CancellationToken ct = default)
    {
        EnsureConfigured(config);
        using var imap = await ConnectImapAsync(config, ct).ConfigureAwait(false);
        await imap.DisconnectAsync(true, ct).ConfigureAwait(false);

        using var smtp = new SmtpClient();
        await ConnectSmtpAsync(smtp, config, ct).ConfigureAwait(false);
        await smtp.DisconnectAsync(true, ct).ConfigureAwait(false);
    }

    private static async Task<ImapClient> ConnectImapAsync(MailAccountConfig config, CancellationToken ct)
    {
        var client = new ImapClient();
        try
        {
            var implicitTls = config.ImapPort != 143 && config.ImapSsl;
            await ConnectAndAuthenticateAsync(client, config, "IMAP", config.ImapHost,
                config.ImapPort, implicitTls, ct).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static Task ConnectSmtpAsync(SmtpClient client, MailAccountConfig config, CancellationToken ct)
    {
        var implicitTls = config.SmtpPort != 587 && config.SmtpSsl;
        return ConnectAndAuthenticateAsync(client, config, "SMTP", config.SmtpHost,
            config.SmtpPort, implicitTls, ct);
    }

    private static async Task ConnectAndAuthenticateAsync(MailService client, MailAccountConfig config,
        string protocol, string host, int port, bool implicitTls, CancellationToken ct)
    {
        var secure = implicitTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        try
        {
            await client.ConnectAsync(host.Trim(), port, secure, ct).ConfigureAwait(false);
        }
        catch (NotSupportedException ex) when (secure == SecureSocketOptions.StartTls)
        {
            throw new InvalidOperationException($"{protocol} {host}:{port} 不支持必需的 STARTTLS。请检查服务器和端口。", ex);
        }
        catch (SslHandshakeException ex)
        {
            throw new InvalidOperationException($"{protocol} {host}:{port} 的 TLS 握手失败。请检查端口及服务器证书是否受信任、有效且匹配主机名。", ex);
        }

        await client.AuthenticateAsync(config.Email.Trim(), config.GetPassword(), ct).ConfigureAwait(false);
    }

    private static void EnsureConfigured(MailAccountConfig config)
    {
        if (!config.IsConfigured)
            throw new InvalidOperationException("请先配置邮箱账号（川大默认为 mail.scu.edu.cn）。");
        if (string.IsNullOrEmpty(config.GetPassword()))
            throw new InvalidOperationException("邮箱密码无效，请重新在设置里填写。");
    }

    private static List<string> SplitAddresses(string to) =>
        (to ?? "")
            .Split([';', ',', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(a => a.Contains('@'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string FormatMailbox(MailboxAddress? mb)
    {
        if (mb == null) return "";
        if (!string.IsNullOrWhiteSpace(mb.Name)) return mb.Name.Trim();
        return mb.Address ?? "";
    }

    // 先按 Html 中实际引用的 Content-ID 查图，避免解码无关附件。
    private static readonly Regex InlineImageReference = new(
        """(?<![\w-])cid:([^\s"'<>),;]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string InlineCidImages(MimeMessage msg, string html)
    {
        static string NormalizeId(string id) => Uri.UnescapeDataString(System.Net.WebUtility.HtmlDecode(id))
            .Trim().Trim('<', '>').Trim();

        var matches = InlineImageReference.Matches(html);
        if (matches.Count == 0)
            return html;

        var referencedIds = matches.Select(match => NormalizeId(match.Groups[1].Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var images = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        const int maxImageBytes = 8 * 1024 * 1024;
        const int maxTotalBytes = 24 * 1024 * 1024;
        var usedBytes = 0;
        foreach (var part in msg.BodyParts.OfType<MimePart>())
        {
            if (part.ContentId is not { Length: > 0 } contentId || part.Content == null)
                continue;
            var id = NormalizeId(contentId);
            if (!referencedIds.Contains(id) || images.ContainsKey(id))
                continue;

            var mime = part.ContentType.MimeType;
            if (mime.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                mime = GuessImageMime(part.FileName) ?? mime;
            else if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                using var image = new MemoryStream();
                part.Content.DecodeTo(image);
                if (image.Length == 0 || image.Length > maxImageBytes || usedBytes + image.Length > maxTotalBytes)
                    continue;

                usedBytes += (int)image.Length;
                images[id] = $"data:{mime};base64,{Convert.ToBase64String(image.GetBuffer(), 0, (int)image.Length)}";
                if (images.Count == referencedIds.Count)
                    break;
            }
            catch (IOException) { /* 单张图损坏时仍可阅读正文。 */ }
            catch (FormatException) { /* 单张图损坏时仍可阅读正文。 */ }
        }

        return InlineImageReference.Replace(html, match =>
            images.GetValueOrDefault(NormalizeId(match.Groups[1].Value)) ?? match.Value);
    }

    private static string? GuessImageMime(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            _ => null,
        };
    }

    private static string CleanBodyText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        // 去掉控制符（保留换行/制表），避免个别信把二进制渣滓当正文
        var t = Regex.Replace(text, @"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F]", "");
        t = Regex.Replace(t, "[ \\t]+", " ");
        t = Regex.Replace(t, @"[ \t]*\r?\n[ \t]*", "\n");
        t = Regex.Replace(t, @"\n{3,}", "\n\n");
        return t.Trim();
    }

    private static string StripHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var t = Regex.Replace(html, "(?is)<script.*?>.*?</script>", " ");
        t = Regex.Replace(t, "(?is)<style.*?>.*?</style>", " ");
        t = Regex.Replace(t, "(?is)<head.*?>.*?</head>", " ");
        t = Regex.Replace(t, "(?i)<br\\s*/?>", "\n");
        t = Regex.Replace(t, "(?i)</p>", "\n");
        t = Regex.Replace(t, "(?i)</div>", "\n");
        t = Regex.Replace(t, "(?i)</tr>", "\n");
        t = Regex.Replace(t, "(?i)</h[1-6]>", "\n");
        t = Regex.Replace(t, "(?i)<hr[^>]*>", "\n");
        t = Regex.Replace(t, "<[^>]+>", " ");
        t = System.Net.WebUtility.HtmlDecode(t);
        return CleanBodyText(t);
    }
}
