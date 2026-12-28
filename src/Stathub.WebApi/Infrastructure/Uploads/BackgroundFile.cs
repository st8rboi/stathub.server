using Stathub.Infrastructure.Storage;
using Stathub.Modules.Media.Application;
using Stathub.Shared.Exceptions;

namespace Stathub.WebApi.Infrastructure.Uploads;

internal sealed class BackgroundFile(ILogoStorage storage, ILogger logger) : IBackgroundStorage
{
    // Оставляем запас под multipart в общем лимите запроса 10 МБ.
    public const long MaxBytes = 8 * 1024 * 1024;

    public static async Task<BackgroundUpload> ValidateAsync(Stream stream, string contentType, CancellationToken ct)
    {
        if (stream.Length is < 12 or > MaxBytes)
            throw new DomainException("Выберите изображение PNG, JPEG или WebP до 8 МБ.");

        var header = new byte[12];
        await stream.ReadExactlyAsync(header, ct);
        stream.Position = 0;
        var extension = contentType.ToLowerInvariant() switch
        {
            "image/png" when header.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) => ".png",
            "image/jpeg" when header.AsSpan().StartsWith(new byte[] { 255, 216, 255 }) => ".jpg",
            "image/webp" when header.AsSpan().StartsWith("RIFF"u8) && header.AsSpan(8).SequenceEqual("WEBP"u8) => ".webp",
            _ => throw new DomainException("Файл не соответствует формату PNG, JPEG или WebP.")
        };
        return new BackgroundUpload(stream, extension);
    }

    public Task<string> SaveAsync(Stream content, string extension, CancellationToken ct) =>
        storage.SaveAsync(content, extension, ct);

    public async Task DeleteAsync(string url)
    {
        try
        {
            await storage.DeleteAsync(url, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Ссылка уже изменена. Сбой уборки не должен отменять успешный ответ.
            logger.LogWarning(e, "Не удалось удалить неиспользуемый фон {Url}", url);
        }
    }
}
