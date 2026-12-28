using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Media.Application;

public enum BackgroundKind { Schedule, Header }

public sealed record MediaBackgroundsDto(string? ScheduleUrl, string? HeaderUrl);

public interface IBackgroundRepository
{
    Task<string?> GetAsync(BackgroundKind kind, Guid ownerId, CancellationToken ct);
    Task<string?> ReplaceAsync(BackgroundKind kind, Guid ownerId, string? url, CancellationToken ct);
}

public sealed record BackgroundUpload(Stream Content, string Extension);

public interface IBackgroundStorage
{
    Task<string> SaveAsync(Stream content, string extension, CancellationToken ct);
    Task DeleteAsync(string url);
}

public sealed class MediaBackgroundService(IBackgroundRepository repository, IMediaAccess access)
{
    public Task<string?> GetHeaderAsync(Guid leagueId, CancellationToken ct) =>
        repository.GetAsync(BackgroundKind.Header, leagueId, ct);

    public async Task<MediaBackgroundsDto> GetAsync(Guid tournamentId, Guid leagueId, CancellationToken ct)
    {
        await EnsureAccessAsync(ct);
        return new MediaBackgroundsDto(
            await repository.GetAsync(BackgroundKind.Schedule, tournamentId, ct),
            await GetHeaderAsync(leagueId, ct));
    }

    public async Task<string?> ChangeAsync(
        Guid tournamentId, Guid leagueId, BackgroundKind kind, IBackgroundStorage storage,
        BackgroundUpload? upload, CancellationToken ct)
    {
        await EnsureAccessAsync(ct);
        var ownerId = kind switch
        {
            BackgroundKind.Schedule => tournamentId,
            BackgroundKind.Header => leagueId,
            _ => throw new DomainException("Неизвестный тип фона.")
        };

        var url = upload is null ? null : await storage.SaveAsync(upload.Content, upload.Extension, ct);
        string? previous;
        try
        {
            previous = await repository.ReplaceAsync(kind, ownerId, url, ct);
        }
        catch
        {
            if (url is not null) await storage.DeleteAsync(url);
            throw;
        }

        if (previous is not null) await storage.DeleteAsync(previous);
        return url;
    }

    private async Task EnsureAccessAsync(CancellationToken ct)
    {
        if (!await access.CanUseMediaAsync(ct))
            throw new ForbiddenException("Медиа доступны на тарифе Premium.");
    }
}
