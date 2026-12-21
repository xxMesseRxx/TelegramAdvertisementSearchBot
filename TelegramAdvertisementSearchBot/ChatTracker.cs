using System.Text.Json;
using TL;
using WTelegram;

namespace TelegramAdvertisementSearchBot;

/// <summary>
/// Помнит последнее обработанное сообщение в каждом чате (защита от дублей после перезапуска)
/// и, если включено, отмечает обработанные сообщения прочитанными (пачкой раз в пару секунд,
/// чтобы не слать запрос на каждое сообщение).
/// </summary>
public sealed class ChatTracker
{
    private readonly Client _client;
    private readonly bool _markRead;
    private readonly string _statePath;
    private readonly object _lock = new();
    private readonly Dictionary<long, int> _last;
    private readonly Dictionary<long, (InputPeer Peer, int MaxId)> _pendingRead = new();
    private bool _dirty;

    public ChatTracker(Client client, bool markRead, string statePath)
    {
        _client = client;
        _markRead = markRead;
        _statePath = statePath;
        _last = Load(statePath);
    }

    /// <summary>Id последнего обработанного сообщения в чате (0 — ничего не обрабатывали).</summary>
    public int Last(long chatId)
    {
        lock (_lock) return _last.GetValueOrDefault(chatId);
    }

    /// <summary>Сообщение ещё не обрабатывали?</summary>
    public bool IsNew(long chatId, int msgId) => msgId > Last(chatId);

    /// <summary>Сообщение обработано: запомнить и (по настройке) поставить в очередь на «прочитано».</summary>
    public void Processed(long chatId, int msgId, InputPeer? peer)
    {
        lock (_lock)
        {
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
    public async Task FlushAsync()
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
                await _client.ReadHistory(peer, maxId);
            }
            catch (Exception ex)
            {
                // Не страшно: следующее сообщение в этом чате отметит и это
                Console.Error.WriteLine($"Не удалось отметить прочитанным чат {chatId}: {ex.Message}");
            }
        }

        if (json is not null)
            File.WriteAllText(_statePath, json);
    }

    /// <summary>Фоновый цикл: раз в пару секунд сбрасывает накопленное. Завершается по отмене.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) { break; }

            try { await FlushAsync(); }
            catch (Exception ex) { Console.Error.WriteLine($"Ошибка сохранения: {ex.Message}"); }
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
            Console.Error.WriteLine($"Не смог прочитать {path} ({ex.Message}), начинаю с чистого состояния.");
        }
        return new();
    }
}
