using System.Globalization;
using System.Text.RegularExpressions;

namespace TelegramAdvertisementSearchBot;

/// <summary>Решает, подходит ли текст поста под требования.</summary>
public sealed class MessageFilter
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    // Число: «600», «1 200», «1.200», «1,8»
    private const string Number = @"(\d{1,3}(?:[ \u00A0.,]\d{3})+|\d+(?:[.,]\d{1,2})?)";

    // Строки, где «$» относится не к аренде (депозит и т.п.) — в запасном разборе пропускаем
    private static readonly Regex NotRentLine = new(
        @"депозит|залог|предоплат|предоплата|комисси|услуг|коммунал|deposit", Opts, Timeout);

    // Запасной вариант (слова «Цена» нет): «700$», «$ 500», «850 у.е.», «500 usd»
    private static readonly Regex MoneyBefore = new(Number + @"\s*(?:\$|у\.?\s?е\b|usd|долл)", Opts, Timeout);
    private static readonly Regex MoneyAfter = new(@"\$\s*" + Number, Opts, Timeout);

    private readonly Regex[] _include;
    private readonly Regex[] _exclude;
    private readonly decimal? _maxPrice;
    private readonly Regex _priceLabel;
    private readonly Regex _priceBefore;

    public MessageFilter(Settings s)
    {
        _include = s.Include.Select(Compile).ToArray();
        _exclude = s.Exclude.Select(Compile).ToArray();
        _maxPrice = s.MaxPrice;

        // «Цена: 500$», «Цена - $800», «▪️Цена: $ 500», «Цена- $800». Число в той же строке, что и метка.
        // Метка — отдельное слово (чтобы не ловить «Центр»), допускаются «Цен:» и «Цена»/«Цены».
        var label = s.PriceLabel.Equals("Цена", StringComparison.OrdinalIgnoreCase)
            ? @"цен[аы]?"
            : Regex.Escape(s.PriceLabel);
        _priceLabel = new Regex(@"(?<!\p{L})" + label + @"(?!\p{L})[^\d\r\n]{0,20}" + Number, Opts, Timeout);
        _priceBefore = new Regex(@"(?<![\d.,])" + Number + @"\s*\$?\s*" + label + @"(?!\p{L})", Opts, Timeout);
    }

    public bool IsMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (_exclude.Any(r => r.IsMatch(text))) return false;
        // Если Include пуст — подходит всё, что не исключено
        if (_include.Length > 0 && !_include.Any(r => r.IsMatch(text))) return false;

        if (_maxPrice is { } max)
        {
            var price = ExtractPrice(text);
            // Цена не указана / не распознана («договорная») — не подходит
            if (price is null || price > max) return false;
        }
        return true;
    }

    /// <summary>Достаёт цену из текста объявления (null, если не нашли). Публичный — для проверки на примерах.</summary>
    public decimal? ExtractPrice(string text)
    {
        var m = _priceLabel.Match(text);
        if (m.Success) return Parse(m.Groups[1].Value);

        // Число перед меткой: «#450цена», «500 цена месяца»
        m = _priceBefore.Match(text);
        if (m.Success) return Parse(m.Groups[1].Value);

        // Слова «Цена» нет — ищем первое «денежное» число в строках, не относящихся к депозиту/комиссии
        foreach (var line in text.Split('\n'))
        {
            if (NotRentLine.IsMatch(line)) continue;
            var mm = MoneyBefore.Match(line);
            if (!mm.Success) mm = MoneyAfter.Match(line);
            if (mm.Success) return Parse(mm.Groups[1].Value);
        }
        return null;
    }

    private static decimal? Parse(string raw)
    {
        raw = raw.Trim();
        // «1 200» / «1.200» / «1,200» — разделители тысяч; иначе «1,8» — десятичная запятая
        raw = Regex.IsMatch(raw, @"^\d{1,3}([ \u00A0.,]\d{3})+$")
            ? Regex.Replace(raw, @"[ \u00A0.,]", "")
            : raw.Replace(',', '.');
        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static Regex Compile(string pattern) =>
        pattern.StartsWith("re:", StringComparison.OrdinalIgnoreCase)
            ? new Regex(pattern[3..], Opts, Timeout)
            : new Regex(Regex.Escape(pattern), Opts, Timeout);
}
