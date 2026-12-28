using Microsoft.EntityFrameworkCore;
using Npgsql;
using Stathub.Modules.Media.Application;
using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Media.Infrastructure.Persistence;

internal sealed class BackgroundRepository(MediaDbContext db) : IBackgroundRepository
{
    public Task<string?> GetAsync(BackgroundKind kind, Guid ownerId, CancellationToken ct) =>
        db.Backgrounds.Where(b => b.Kind == kind && b.OwnerId == ownerId)
            .Select(b => b.Url).SingleOrDefaultAsync(ct);

    public async Task<string?> ReplaceAsync(BackgroundKind kind, Guid ownerId, string? url, CancellationToken ct)
    {
        var row = await db.Backgrounds.FindAsync([kind, ownerId], ct);
        var previous = row?.Url;
        if (row is null)
        {
            if (url is null) return null;
            db.Backgrounds.Add(new MediaBackground { Kind = kind, OwnerId = ownerId, Url = url });
        }
        else if (url is null)
            db.Backgrounds.Remove(row);
        else
            row.Url = url;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e is DbUpdateConcurrencyException ||
            e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new ConflictException("Фон уже изменён. Обновите страницу и повторите попытку.");
        }

        return previous;
    }
}
