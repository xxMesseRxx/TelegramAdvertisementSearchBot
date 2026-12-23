namespace TelegramAdvertisementSearchBot;

/// <summary>Консольный лог с датой и временем.</summary>
public static class Log
{
    public static void Info(string text) => Console.WriteLine($"[{DateTime.Now:dd.MM HH:mm:ss}] {text}");

    public static void Error(string text) => Console.Error.WriteLine($"[{DateTime.Now:dd.MM HH:mm:ss}] {text}");
}
