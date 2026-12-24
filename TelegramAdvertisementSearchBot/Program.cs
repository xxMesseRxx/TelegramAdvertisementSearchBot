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
    Log.Error("Заполни ApiId, ApiHash и Phone в appsettings.Local.json (см. README.md).");
    return 1;
}

var filter = new MessageFilter(settings);

WTelegram.Helpers.Log = (level, text) =>
{
    if (level >= 3) Log.Error(text); // только предупреждения и ошибки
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

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

// Помнит обработанное по каждому чату и (по настройке) отмечает прочитанным. Переживает пересоздание клиента.
var tracker = new ChatTracker(settings.MarkAsRead, Path.GetFullPath(settings.StatePath));
Log.Info($"Отмечать прочитанным: {(settings.MarkAsRead ? "ВКЛ" : "выкл")}");

var checkEvery = settings.HealthCheckMinutes > 0
    ? TimeSpan.FromMinutes(settings.HealthCheckMinutes)
    : Timeout.InfiniteTimeSpan;
var reconnectPause = TimeSpan.FromSeconds(30);
var firstSession = true;

while (!stop.IsCancellationRequested)
{
    try
    {
        await RunSession(); // возвращается только при обрыве связи или Ctrl+C
    }
    catch (Exception ex)
    {
        Log.Error($"Сбой: {ex.Message}");
    }
    if (stop.IsCancellationRequested) break;

    Log.Info($"Переподключаюсь через {reconnectPause.TotalSeconds} с.");
    try { await Task.Delay(reconnectPause, stop.Token); }
    catch (OperationCanceledException) { }
}
return 0;

// Один «сеанс»: подключиться, догнать пропущенное, слушать новые сообщения, пока есть связь
async Task RunSession()
{
    using var client = new Client(Config);

    // Пока идёт догон пропущенного, новые сообщения копим в очереди, потом обрабатываем
    var gate = new object();
    var scanning = true;
    var queued = new List<(Message Msg, IDictionary<long, ChatBase> Chats)>();
    var processing = new SemaphoreSlim(1); // по одному сообщению за раз
    var closed = false;

    // Заполняются после входа (до этого сообщения только копятся в очереди)
    InputPeer target = InputPeer.Self;
    Messages_Dialogs dialogs = null!;
    HashSet<long>? sourceIds = null;

    // Библиотека сначала сама пытается восстановить связь; ReactorError — значит, не смогла
    var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.OnOther += other =>
    {
        if (other is ReactorError error) lost.TrySetResult(error.Exception.Message);
        return Task.CompletedTask;
    };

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

    var me = await client.LoginUserIfNeeded();
    Log.Info($"Вошли как {me} (id {me.id})");

    // Куда пересылать
    target = await ResolveTarget(client, settings.Target, me);

    // Какие чаты слушать
    await LoadChats();
    if (sourceIds is null)
        Log.Info("Мониторим все группы и каналы.");
    else if (firstSession)
    {
        Log.Info($"Мониторим чатов: {sourceIds.Count}");
        foreach (var id in sourceIds)
            Console.WriteLine($"  - {dialogs.chats.GetValueOrDefault(id)?.Title ?? id.ToString()}");
    }

    try { await CatchUp(); }
    catch (Exception ex) { Log.Error($"Ошибка догона пропущенных сообщений: {ex.Message}"); }
    firstSession = false;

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

    using var flushStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
    var flushLoop = tracker.RunAsync(client, flushStop.Token);

    Log.Info("Работаем. Ctrl+C для выхода.");
    await WaitForDisconnect();

    flushStop.Cancel();
    await flushLoop;

    // Дождаться сообщения, которое сейчас обрабатывается, и больше не принимать новые:
    // всё, что придёт после этого, подберёт догон в следующем сеансе
    await processing.WaitAsync();
    closed = true;
    processing.Release();

    await tracker.FlushAsync(client); // досохранить состояние и «прочитано»

    // Список диалогов и отслеживаемых чатов (перечитывается при каждой проверке)
    async Task LoadChats()
    {
        var loaded = await client.Messages_GetAllDialogs();
        var ids = ResolveSources(loaded, settings.SourceChats);
        if (!string.IsNullOrWhiteSpace(settings.SourceFolder))
        {
            var folderIds = await ResolveFolder(client, settings.SourceFolder);
            ids ??= new HashSet<long>();
            ids.UnionWith(folderIds);
        }
        dialogs = loaded;
        sourceIds = ids;
    }

    // Ждём обрыва связи. Заодно раз в HealthCheckMinutes проверяем, что связь жива, и подбираем
    // сообщения, которые могли потеряться, пока библиотека сама восстанавливала соединение
    async Task WaitForDisconnect()
    {
        while (!stop.IsCancellationRequested)
        {
            var delay = Task.Delay(checkEvery, stop.Token);
            if (await Task.WhenAny(delay, lost.Task) == lost.Task)
            {
                Log.Error($"Связь потеряна: {await lost.Task}");
                return;
            }
            if (stop.IsCancellationRequested) return;

            try
            {
                await LoadChats().WaitAsync(TimeSpan.FromMinutes(1)); // зависший запрос тоже считаем обрывом
                await CatchUp();
            }
            catch (RpcException ex)
            {
                // Telegram ответил ошибкой — значит, связь есть, пересоздавать клиента незачем
                Log.Error($"Ошибка проверки: {ex.Message}");
            }
            catch (Exception ex)
            {
                Log.Error($"Проверка связи не прошла: {ex.Message}");
                return;
            }
        }
    }

    // Обработать одно сообщение: переслать, если подходит; запомнить; поставить «прочитано».
    // false — не получилось (попробуем снова при следующем догоне)
    async Task<bool> Process(Message msg, IDictionary<long, ChatBase> chatHints, bool throttle)
    {
        await processing.WaitAsync();
        try
        {
            if (closed) return false;
            if (msg.flags.HasFlag(Message.Flags.out_)) return true;          // свои сообщения не трогаем
            var peer = msg.peer_id;
            if (peer is not (PeerChat or PeerChannel)) return true;          // только группы/каналы, не личка
            if (sourceIds is not null && !sourceIds.Contains(peer.ID)) return true;
            if (!tracker.IsNew(peer.ID, msg.id)) return true;                // уже обрабатывали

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
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Ошибка обработки сообщения {msg.id}: {ex.Message}");
            return false;
        }
        finally
        {
            processing.Release();
        }
    }

    async Task Forward(Message msg, ChatBase? chat)
    {
        var title = chat?.Title ?? msg.peer_id.ID.ToString();
        Log.Info($"Совпадение в «{title}»: {Shorten(msg.message)}");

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

    // Проход по пропущенным сообщениям отслеживаемых чатов (от старых к новым).
    // При запуске программы — по непрочитанным (если ScanUnreadOnStart), при проверках и после переподключения —
    // по всему, что появилось с прошлой проверки (даже если уже прочитано с телефона).
    async Task CatchUp()
    {
        var total = 0;
        foreach (var d in dialogs.dialogs.OfType<Dialog>())
        {
            if (d.peer is not (PeerChat or PeerChannel)) continue;
            if (sourceIds is not null && !sourceIds.Contains(d.peer.ID)) continue;
            if (dialogs.chats.GetValueOrDefault(d.peer.ID) is not { } chat) continue;

            var checkedUpTo = tracker.CheckedUpTo(d.peer.ID);
            int minId;
            if (firstSession)
            {
                if (!settings.ScanUnreadOnStart) { tracker.SetChecked(d.peer.ID, d.top_message); continue; }
                // Начинаем после того, что прочитано в Telegram ИЛИ уже обработано нами (что больше)
                minId = Math.Max(d.read_inbox_max_id, checkedUpTo);
            }
            else
                minId = checkedUpTo > 0 ? checkedUpTo : d.read_inbox_max_id;

            if (d.top_message <= minId) { tracker.SetChecked(d.peer.ID, d.top_message); continue; }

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

            var allDone = true;
            foreach (var m in collected.OrderBy(m => m.ID))
            {
                if (stop.IsCancellationRequested) return;
                if (m is Message msg)
                {
                    if (tracker.IsNew(d.peer.ID, msg.id)) total++;
                    allDone &= await Process(msg, dialogs.chats, throttle: true);
                }
                else tracker.Processed(d.peer.ID, m.ID, input); // служебные сообщения: просто считаем прочитанными
            }
            if (allDone) tracker.SetChecked(d.peer.ID, d.top_message);
        }
        if (total > 0) Log.Info($"Догнали пропущенные сообщения: {total}");
    }
}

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
        Log.Error($"Предупреждение: папка «{folderName}» не найдена.");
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
        if (matches.Count == 0) Log.Error($"Предупреждение: чат «{key}» не найден среди твоих диалогов.");
        foreach (var m in matches) result.Add(m.ID);
    }
    return result;
}

static string Shorten(string s) => s.Length <= 80 ? s.Replace('\n', ' ') : s[..80].Replace('\n', ' ') + "…";
