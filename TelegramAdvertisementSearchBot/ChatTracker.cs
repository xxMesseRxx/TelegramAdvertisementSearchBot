using System.Text.Json;
using TL;
using WTelegram;

namespace TelegramAdvertisementSearchBot;

/// <summary>
/// Помнит, что уже обработано в каждом чате (защита от дублей), и, если включено,
/// отмечает обработанные сообщения прочитанными (пачкой раз в пару секунд,
/// чтобы не слать запрос на каждое сообщение). Живёт дольше клиента: переживает его пересоздание.
/// </summary>
public sealed class ChatTracker
{
    private readonly bool _markRead;
    private readonly string _statePath;
    private readonly object _lock = new();
    private readonly Dictionary<long, int> _last;    // максимальный обработанный id (пишется в файл)
    private readonly Dictionary<long, int> _checked; // всё до этого id включительно точно проверено
    private readonly HashSet<(long ChatId, int MsgId)> _seen = new(); // обработанное выше _checked
    private readonly Dictionary<long, (InputPeer Peer, int MaxId)> _pendingRead = new();
    private bool _dirty;

    public ChatTracker(bool markRead, string statePath)
    {
        _markRead = markRead;
        _statePath = statePath;
        _last = Load(statePath);
        _checked = new(_last);
    }

    /// <summary>Id, до которого чат точно проверен (0 — ещё не проверяли).</summary>
    public int CheckedUpTo(long chatId)
    {
        lock (_lock) return _checked.GetValueOrDefault(chatId);
    }

    /// <summary>Отметить, что всё в чате до этого id включительно проверено.</summary>
    public void SetChecked(long chatId, int msgId)
    {
        lock (_lock)
        {
            if (msgId <= _checked.GetValueOrDefault(chatId)) return;
            _checked[chatId] = msgId;
            _seen.RemoveWhere(x => x.ChatId == chatId && x.MsgId <= msgId);
        }
    }

    /// <summary>Сообщение ещё не обрабатывали?</summary>
    public bool IsNew(long chatId, int msgId)
    {
        lock (_lock) return msgId > _checked.GetValueOrDefault(chatId) && !_seen.Contains((chatId, msgId));
    }

    /// <summary>Сообщение обработано: запомнить и (по настройке) поставить в очередь на «прочитано».</summary>
    public void Processed(long chatId, int msgId, InputPeer? peer)
    {
        lock (_lock)
        {
            _seen.Add((chatId, msgId));
            if (msgId > _last.GetValueOrDefault(chatId))
            {
                _last[chatId] = msgId;
                _dirty = true;
            }
            if (_markRead && peer is not null && msgId > _pendingRead.GetValueOrDefault(chatId).MaxId)
                _pendingRead[chatId] = (peer, msgId);
        }
    }

    /// <summary>Отправить накопленные «прочитано» и сохранить состояние.</summary>
    public async Task FlushAsync(Client client)
    {
        List<KeyValuePair<long, (InputPeer Peer, int MaxId)>> toRead;
        string? json = null;
        lock (_lock)
        {
            toRead = _pendingRead.ToList();
            _pendingRead.Clear();
            if (_dirty)
            {
                json = JsonSerializer.Serialize(_last);
                _dirty = false;
            }
        }

        foreach (var (chatId, (peer, maxId)) in toRead)
        {
            try
            {
                await client.ReadHistory(peer, maxId);
            }
            catch (Exception ex)
            {
                // Не страшно: следующее сообщение в этом чате отметит и это
                Log.Error($"Не удалось отметить прочитанным чат {chatId}: {ex.Message}");
            }
        }

        if (json is not null)
            File.WriteAllText(_statePath, json);
    }

    /// <summary>Фоновый цикл: раз в пару секунд сбрасывает накопленное. Завершается по отмене.</summary>
    public async Task RunAsync(Client client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) { break; }

            try { await FlushAsync(client); }
            catch (Exception ex) { Log.Error($"Ошибка сохранения: {ex.Message}"); }
        }
    }

    private static Dictionary<long, int> Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Dictionary<long, int>>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception ex)
        {
            Log.Error($"Не смог прочитать {path} ({ex.Message}), начинаю с чистого состояния.");
        }
        return new();
    }
}
