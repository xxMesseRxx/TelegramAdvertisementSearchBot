using Microsoft.Extensions.Configuration;
using TelegramAdvertisementSearchBot;
using TL;
using WTelegram;

var config = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .AddJsonFile("appsettings.Local.json", optional: true) // секреты, в git не попадает
    .AddEnvironmentVariables("TGSEARCH_")
    .Build();

var settings = config.Get<Settings>() ?? new Settings();
if (settings.ApiId == 0 || string.IsNullOrWhiteSpace(settings.ApiHash) || string.IsNullOrWhiteSpace(settings.Phone))
{
    Console.Error.WriteLine("Заполни ApiId, ApiHash и Phone в appsettings.Local.json (см. README.md).");
    return 1;
}

var filter = new MessageFilter(settings);

WTelegram.Helpers.Log = (level, text) =>
{
    if (level >= 3) Console.Error.WriteLine(text); // только предупреждения и ошибки
};

string? Config(string what) => what switch
{
    "api_id" => settings.ApiId.ToString(),
    "api_hash" => settings.ApiHash,
    "phone_number" => settings.Phone,
    "session_pathname" => Path.GetFullPath(settings.SessionPath),
    "password" => settings.Password ?? Prompt("Пароль 2FA: "),
    "verification_code" => Prompt("Код из Telegram: "),
    _ => null
};

static string Prompt(string text)
{
    Console.Write(text);
    return Console.ReadLine() ?? "";
}

using var client = new Client(Config);
var me = await client.LoginUserIfNeeded();
Console.WriteLine($"Вошли как {me} (id {me.id})");

// Куда пересылать
InputPeer target = await ResolveTarget(client, settings.Target, me);

// Какие чаты слушать
var dialogs = await client.Messages_GetAllDialogs();
var sourceIds = ResolveSources(dialogs, settings.SourceChats);
if (!string.IsNullOrWhiteSpace(settings.SourceFolder))
{
    var folderIds = await ResolveFolder(client, settings.SourceFolder);
    sourceIds ??= new HashSet<long>();
    sourceIds.UnionWith(folderIds);
}
Console.WriteLine(sourceIds is null
    ? "Мониторим все группы и каналы."
    : $"Мониторим чатов: {sourceIds.Count}");
if (sourceIds is not null)
    foreach (var id in sourceIds)
        Console.WriteLine($"  - {dialogs.chats.GetValueOrDefault(id)?.Title ?? id.ToString()}");

// Помнит обработанное по каждому чату и (по настройке) отмечает прочитанным
var tracker = new ChatTracker(client, settings.MarkAsRead, Path.GetFullPath(settings.StatePath));
Console.WriteLine($"Отмечать прочитанным: {(settings.MarkAsRead ? "ВКЛ" : "выкл")}");

// Пока идёт стартовый проход по непрочитанным, новые сообщения копим в очереди (и не блокируем обработчик
// библиотеки), потом обрабатываем по порядку — так ничего не потеряется и не перепутается.
var gate = new object();
var scanning = settings.ScanUnreadOnStart;
var queued = new List<(Message Msg, IDictionary<long, ChatBase> Chats)>();

client.OnUpdates += async updates =>
{
    foreach (var update in updates.UpdateList)
    {
        MessageBase? message = update switch
        {
            UpdateNewMessage u => u.message, // включая UpdateNewChannelMessage
            _ => null
        };
        if (message is not Message msg) continue;

        lock (gate)
        {
            if (scanning)
            {
                queued.Add((msg, updates.Chats));
                continue;
            }
        }
        await Process(msg, updates.Chats, throttle: false);
    }
};

// Обработать одно сообщение: переслать, если подходит; запомнить; поставить «прочитано»
async Task Process(Message msg, IDictionary<long, ChatBase> chatHints, bool throttle)
{
    try
    {
        if (msg.flags.HasFlag(Message.Flags.out_)) return;               // свои сообщения не трогаем
        var peer = msg.peer_id;
        if (peer is not (PeerChat or PeerChannel)) return;               // только группы/каналы, не личка
        if (sourceIds is not null && !sourceIds.Contains(peer.ID)) return;
        if (!tracker.IsNew(peer.ID, msg.id)) return;                     // уже обрабатывали (повтор/перезапуск)

        // Берём чат из диалогов (там полный access_hash); в обновлениях бывают урезанные "min"-объекты -> CHANNEL_INVALID
        var chat = dialogs.chats.GetValueOrDefault(peer.ID) ??
                   (chatHints.TryGetValue(peer.ID, out var hinted) ? hinted : null);

        if (filter.IsMatch(msg.message))
        {
            await Forward(msg, chat);
            if (throttle) await Task.Delay(500); // при пачке старых сообщений не упираться в лимиты Telegram
        }

        // Дошли сюда без ошибок — считаем прочитанным (при ошибке пересылки останется непрочитанным)
        tracker.Processed(peer.ID, msg.id, chat?.ToInputPeer());
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Ошибка обработки сообщения {msg.id}: {ex.Message}");
    }
}

async Task Forward(Message msg, ChatBase? chat)
{
    var title = chat?.Title ?? msg.peer_id.ID.ToString();
    Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Совпадение в «{title}»: {Shorten(msg.message)}");

    try
    {
        if (chat is not null)
        {
            await client.Messages_ForwardMessages(chat.ToInputPeer(), [msg.id], [Helpers.RandomLong()], target);
            return;
        }
    }
    catch (RpcException ex) when (ex.Code == 400 && ex.Message.Contains("CHAT_FORWARDS_RESTRICTED"))
    {
        // падаем ниже на копирование текста
    }

    // Пересылка запрещена в этой группе — отправляем копию текста со ссылкой
    var link = chat is Channel { username: { Length: > 0 } uname } ? $"\nhttps://t.me/{uname}/{msg.id}" : "";
    await client.SendMessageAsync(target, $"📢 {title}\n\n{msg.message}{link}");
}

// Разовый проход по непрочитанным сообщениям отслеживаемых чатов (от старых к новым)
async Task ScanUnread()
{
    var total = 0;
    foreach (var d in dialogs.dialogs.OfType<Dialog>())
    {
        if (d.peer is not (PeerChat or PeerChannel)) continue;
        if (sourceIds is not null && !sourceIds.Contains(d.peer.ID)) continue;
        if (dialogs.chats.GetValueOrDefault(d.peer.ID) is not { } chat) continue;

        // Начинаем после того, что прочитано в Telegram ИЛИ уже обработано нами (что больше)
        var minId = Math.Max(d.read_inbox_max_id, tracker.Last(d.peer.ID));
        if (d.top_message <= minId) continue;

        var input = chat.ToInputPeer();
        var collected = new List<MessageBase>();
        var offsetId = 0;
        while (collected.Count < settings.UnreadScanLimit)
        {
            var page = await client.Messages_GetHistory(input, offset_id: offsetId, limit: 100, min_id: minId);
            if (page.Messages.Length == 0) break;
            collected.AddRange(page.Messages);
            offsetId = page.Messages.Min(m => m.ID);   // следующая страница — старее этой
            if (page.Messages.Length < 100) break;
        }
        if (collected.Count == 0) continue;

        Console.WriteLine($"Непрочитанные в «{chat.Title}»: {collected.Count}");
        foreach (var m in collected.OrderBy(m => m.ID))
        {
            if (m is Message msg) await Process(msg, dialogs.chats, throttle: true);
            else tracker.Processed(d.peer.ID, m.ID, input); // служебные сообщения: просто считаем прочитанными
        }
        total += collected.Count;
    }
    Console.WriteLine($"Проход по непрочитанным завершён, сообщений: {total}");
}

if (settings.ScanUnreadOnStart)
{
    try { await ScanUnread(); }
    catch (Exception ex) { Console.Error.WriteLine($"Ошибка прохода по непрочитанным: {ex.Message}"); }

    // Обработать накопившиеся за это время новые сообщения, и только потом перейти в обычный режим
    while (true)
    {
        List<(Message Msg, IDictionary<long, ChatBase> Chats)> batch;
        lock (gate)
        {
            if (queued.Count == 0) { scanning = false; break; }
            batch = queued.ToList();
            queued.Clear();
        }
        foreach (var (msg, chats) in batch) await Process(msg, chats, throttle: false);
    }
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
var flushLoop = tracker.RunAsync(cts.Token);

Console.WriteLine("Работаем. Ctrl+C для выхода.");
try { await Task.Delay(Timeout.Infinite, cts.Token); }
catch (OperationCanceledException) { }

await flushLoop;
await tracker.FlushAsync(); // досохранить состояние и «прочитано»
return 0;

static async Task<InputPeer> ResolveTarget(Client client, string target, User me)
{
    if (string.IsNullOrWhiteSpace(target) || target.Equals("me", StringComparison.OrdinalIgnoreCase))
        return InputPeer.Self;

    if (target.StartsWith('+') || target.All(char.IsDigit))
    {
        var contacts = await client.Contacts_GetContacts();
        var digits = new string(target.Where(char.IsDigit).ToArray());
        var user = contacts.users.Values.FirstOrDefault(u => u.phone == digits);
        if (user is not null) return user;
        if (long.TryParse(target, out var uid) && contacts.users.TryGetValue(uid, out var byId)) return byId;
        throw new Exception($"Не нашёл «{target}» среди контактов. Укажи @username или добавь аккаунт в контакты.");
    }

    var resolved = await client.Contacts_ResolveUsername(target.TrimStart('@'));
    return resolved.UserOrChat.ToInputPeer();
}

static async Task<HashSet<long>> ResolveFolder(Client client, string folderName)
{
    var result = new HashSet<long>();
    var filters = await client.Messages_GetDialogFilters();
    var folder = filters.filters.FirstOrDefault(f =>
        f?.Title?.text.Equals(folderName.Trim(), StringComparison.OrdinalIgnoreCase) == true);
    if (folder is null)
    {
        Console.Error.WriteLine($"Предупреждение: папка «{folderName}» не найдена.");
        return result;
    }

    foreach (var peer in folder.IncludePeers.Concat(folder.PinnedPeers))
        if (peer is InputPeerChat or InputPeerChannel)
            result.Add(peer.ID);
    return result;
}

static HashSet<long>? ResolveSources(Messages_Dialogs dialogs, List<string> wanted)
{
    if (wanted.Count == 0) return null;

    var result = new HashSet<long>();
    foreach (var w in wanted)
    {
        var key = w.Trim();
        var matches = dialogs.chats.Values.Where(c =>
            c.Title.Equals(key, StringComparison.OrdinalIgnoreCase) ||
            c.ID.ToString() == key ||
            (c is Channel ch && ch.username is not null && ch.username.Equals(key.TrimStart('@'), StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (matches.Count == 0) Console.Error.WriteLine($"Предупреждение: чат «{key}» не найден среди твоих диалогов.");
        foreach (var m in matches) result.Add(m.ID);
    }
    return result;
}

static string Shorten(string s) => s.Length <= 80 ? s.Replace('\n', ' ') : s[..80].Replace('\n', ' ') + "…";
