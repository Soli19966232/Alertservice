using System.Collections.Concurrent;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// دیکشنری نخ‌امن (Thread-Safe) برای ذخیره تایمرهای فعال
var prealarmTimers = new ConcurrentDictionary<string, CancellationTokenSource>();

// -------------------------------------------------------------
// اندپوینت ۱: دریافت وب‌هوک پیش‌هشدار (PREALLARME)
// مثال: فعال شدن سنسور تشک تخت بدون وجود حرکت
// -------------------------------------------------------------
app.MapPost("/api/webhook/prealarm", (PrealarmRequest req, IConfiguration config, ILogger<Program> logger) =>
{
    var timerMinutes = config.GetValue<int>("AlertSettings:TimerMinutes", 10);
    logger.LogInformation("[پیش‌هشدار] دریافت شد برای بخش: {Area} | نوع آلارم: {AlarmType} | مدت تایمر: {Minutes} دقیقه", 
        req.Area, req.AlarmType, timerMinutes);

    // اگر از قبل تایمری فعال بود لغو و بازنشانی می‌شود
    if (prealarmTimers.TryRemove(req.Area, out var existingCts))
    {
        existingCts.Cancel();
        existingCts.Dispose();
    }

    var cts = new CancellationTokenSource();
    prealarmTimers[req.Area] = cts;

    // شمارش معکوس در پس‌زمینه
    _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(timerMinutes), cts.Token);

            // پس از پایان زمان تایمر، وضعیت به ALLARME تبدیل می‌شود
            logger.LogWarning("[آلارم نهایی] مهلت {Minutes} دقیقه بدون حرکت تمام شد برای: {Area}!", timerMinutes, req.Area);
            await HandleAlarmDispatchAsync(req, config, logger);
            prealarmTimers.TryRemove(req.Area, out _);
        }
        catch (TaskCanceledException)
        {
            logger.LogInformation("[عادی] حرکت سنسور تشخیص داده شد؛ تایمر لغو شد: {Area}", req.Area);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "خطا در مدیریت تایمر آلارم.");
        }
    });

    return Results.Ok(new { status = "PREALLARME_STARTED", area = req.Area, timerMinutes });
});

// -------------------------------------------------------------
// اندپوینت ۲: دریافت وب‌هوک بازگشت به حالت عادی (NOMINALE)
// مثال: بیمار حرکت کرد یا درب بسته شد
// -------------------------------------------------------------
app.MapPost("/api/webhook/reset", (ResetRequest req, ILogger<Program> logger) =>
{
    if (prealarmTimers.TryRemove(req.Area, out var cts))
    {
        cts.Cancel();
        cts.Dispose();
        logger.LogInformation("[عادی - NOMINALE] تایمر لغو شد برای: {Area} | دلیل: {Reason}", req.Area, req.Reason);
        return Results.Ok(new { status = "RESET_SUCCESSFUL", area = req.Area });
    }

    return Results.Ok(new { status = "NO_ACTIVE_TIMER", area = req.Area });
});

// -------------------------------------------------------------
// تابع ارسال ایمیل یا چاپ در کنسول (در صورت خالی بودن تنظیمات ایمیل)
// -------------------------------------------------------------
static async Task HandleAlarmDispatchAsync(PrealarmRequest alertData, IConfiguration config, ILogger logger)
{
    var settings = config.GetSection("AlertSettings");
    var host = settings["SmtpHost"];
    var senderEmail = settings["SenderEmail"];
    var recipientEmail = settings["RecipientEmail"];
    var grafanaUrl = settings["GrafanaUrl"];

    // متن استاندارد طبق بخش 1.3 سند پروژه شرکت Nexeta
    var alertBody = $"""
    سیستم مانیتورینگ بیماران - شرکت Nexeta
    --------------------------------------------------
    • Tipo allarme: {alertData.AlarmType}
    • Timestamp: {DateTime.Now:yyyy-MM-dd HH:mm:ss}
    • Sensori coinvolti: {string.Join(", ", alertData.Sensors)}
    • Livello di gravità: {alertData.Severity}
    • Area / Locale: {alertData.Area}
    • Dashboard Grafana: {grafanaUrl}
    --------------------------------------------------
    اقدام فوری: لطفاً وضعیت بیمار در محل بررسی شود.
    """;

    // اگر تنظیمات ایمیل خالی بود، شبیه‌سازی انجام می‌دهد و در ترمینال چاپ می‌کند
    if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(senderEmail) || string.IsNullOrWhiteSpace(recipientEmail))
    {
        logger.LogWarning("[شبیه‌سازی ارسال ایمیل] تنظیمات SMTP وارد نشده است. متن خروجی:\n{AlertBody}", alertBody);
        return;
    }

    try
    {
        var port = int.Parse(settings["SmtpPort"] ?? "587");
        var password = settings["SenderPassword"];

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Nexeta Alert System", senderEmail));
        message.To.Add(new MailboxAddress("Operator", recipientEmail));
        message.Subject = $"[ALLARME] {alertData.AlarmType} - {alertData.Area}";
        message.Body = new TextPart("plain") { Text = alertBody };

        using var client = new SmtpClient();
        await client.ConnectAsync(host, port, SecureSocketOptions.StartTls);
        if (!string.IsNullOrWhiteSpace(password))
        {
            await client.AuthenticateAsync(senderEmail, password);
        }
        await client.SendAsync(message);
        await client.DisconnectAsync(true);

        logger.LogInformation("ایمیل آلارم با موفقیت به {Recipient} فرستاده شد.", recipientEmail);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "خطا در ارسال ایمیل SMTP.");
    }
}

app.Run("http://0.0.0.0:5000");

// مدل‌های درخواست
public record PrealarmRequest(string Area, string AlarmType, List<string> Sensors, string Severity = "CRITICAL");
public record ResetRequest(string Area, string Reason);