namespace TelegramAdvertisementSearchBot;

public sealed class Settings
{
    /// <summary>api_id с https://my.telegram.org/apps</summary>
    public int ApiId { get; set; }

    /// <summary>api_hash с https://my.telegram.org/apps</summary>
    public string ApiHash { get; set; } = "";

    /// <summary>Телефон аккаунта-наблюдателя, в формате +79991234567</summary>
    public string Phone { get; set; } = "";

    /// <summary>Пароль 2FA (необязательно, иначе спросит в консоли)</summary>
    public string? Password { get; set; }

    /// <summary>Файл сессии (хранит авторизацию, никому не показывать)</summary>
    public string SessionPath { get; set; } = "session.dat";

    /// <summary>Кому пересылать: @username, +телефон или "me" (Избранное)</summary>
    public string Target { get; set; } = "me";

    /// <summary>Название папки Telegram с нужными чатами (например "Для бота"). Добавляется к SourceChats.</summary>
    public string? SourceFolder { get; set; }

    /// <summary>Какие группы/каналы мониторить: названия, @username или числовые id. Пусто = все.</summary>
    public List<string> SourceChats { get; set; } = new();

    /// <summary>Отмечать прочитанным всё, что бот обработал в отслеживаемых чатах (true/false).</summary>
    public bool MarkAsRead { get; set; }

    /// <summary>При запуске один раз пройтись по непрочитанным сообщениям отслеживаемых чатов.</summary>
    public bool ScanUnreadOnStart { get; set; } = true;

    /// <summary>Максимум непрочитанных сообщений на чат при стартовом проходе (берутся самые новые).</summary>
    public int UnreadScanLimit { get; set; } = 500;

    /// <summary>Каждые столько минут клиент пересоздаётся и догоняет пропущенное. 0 = не пересоздавать.</summary>
    public int RestartIntervalMinutes { get; set; } = 10;

    /// <summary>Файл, где бот помнит последнее обработанное сообщение по каждому чату (чтобы не дублировать).</summary>
    public string StatePath { get; set; } = "state.json";

    /// <summary>Пост подходит, если содержит ЛЮБОЕ из этих слов. Префикс "re:" = регулярка.</summary>
    public List<string> Include { get; set; } = new();

    /// <summary>Максимальная цена (включительно: 600 проходит). null = цену не проверять.</summary>
    public decimal? MaxPrice { get; set; }

    /// <summary>Слово, после которого в объявлении указана цена.</summary>
    public string PriceLabel { get; set; } = "Цена";

    /// <summary>Пост отбрасывается, если содержит ЛЮБОЕ из этих слов. Префикс "re:" = регулярка.</summary>
    public List<string> Exclude { get; set; } = new();
}
