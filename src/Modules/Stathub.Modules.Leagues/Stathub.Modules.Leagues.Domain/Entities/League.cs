using Stathub.Modules.Leagues.Domain.Enums;
using Stathub.Shared.Domain;
using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Leagues.Domain.Entities;

public sealed class League : AggregateRoot
{
    public Guid OrganizerId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string Slug { get; private set; } = string.Empty;
    public Sport Sport { get; private set; }
    public string? City { get; private set; }
    public string? Region { get; private set; }
    public LeagueDataSource DataSource { get; private set; }
    public LeagueStatus Status { get; private set; }

    /// <summary>Путь к загруженному логотипу лиги; в БД — только путь, файл лежит в хранилище.</summary>
    public string? LogoUrl { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    private League()
    {
    }

    private League(
        Guid id,
        Guid organizerId,
        string name,
        string slug,
        Sport sport,
        string? city,
        string? region,
        LeagueDataSource dataSource)
    {
        Id = id;
        OrganizerId = organizerId;
        Name = name;
        Slug = slug;
        Sport = sport;
        City = city;
        Region = region;
        DataSource = dataSource;
        Status = LeagueStatus.Draft;
        CreatedAtUtc = DateTime.UtcNow;
    }

    public static League Create(
        Guid organizerId,
        string name,
        string slug,
        Sport sport,
        string? city = null,
        string? region = null,
        LeagueDataSource dataSource = LeagueDataSource.Native)
    {
        if (organizerId == Guid.Empty)
            throw new DomainException("Organizer id обязательное поле.");

        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException("League name обязательное поле.");

        if (string.IsNullOrWhiteSpace(slug))
            throw new DomainException("League slug обязательное поле.");

        if (!Enum.IsDefined(sport))
            throw new DomainException($"Неизвестный вид спорта '{sport}'.");

        if (!Enum.IsDefined(dataSource))
            throw new DomainException($"Неизвестный источник данных '{dataSource}'.");

        return new League(
            Guid.NewGuid(),
            organizerId,
            name.Trim(),
            slug.Trim().ToLowerInvariant(),
            sport,
            NormalizeOptional(city),
            NormalizeOptional(region),
            dataSource);
    }

    /// <summary>
    /// Изменение карточки лиги. Вид спорта и источник данных не меняются: от них зависят
    /// правила и импорт. Опубликованная лига не может остаться без города (см. <see cref="Publish"/>).
    /// </summary>
    public void Update(string name, string slug, string? city, string? region)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new DomainException("Название лиги обязательное поле.");

        if (string.IsNullOrWhiteSpace(slug))
            throw new DomainException("Slug лиги обязательное поле.");

        var normalizedCity = NormalizeOptional(city);
        if (Status == LeagueStatus.Published && normalizedCity is null)
            throw new DomainException("У опубликованной лиги город обязателен.");

        Name = name.Trim();
        Slug = slug.Trim().ToLowerInvariant();
        City = normalizedCity;
        Region = NormalizeOptional(region);
    }

    /// <summary>
    /// Удалить можно только пустую лигу: турниры тянут за собой заявки, матчи и статистику,
    /// которые живут в других модулях. Сначала удаляются турниры.
    /// </summary>
    public static void EnsureCanDelete(int tournamentsCount)
    {
        if (tournamentsCount > 0)
            throw new ConflictException(
                $"Лигу нельзя удалить: в ней есть турниры ({tournamentsCount}). Сначала удалите их или архивируйте лигу.");
    }

    public void Publish()
    {
        if (Status != LeagueStatus.Draft)
            throw new ConflictException($"Только лига в статусе {LeagueStatus.Draft} может быть опубликована.");

        // Без города лига не попадёт в поиск "лиги рядом со мной"
        if (City is null)
            throw new DomainException("Город обязателен для публикации лиги.");

        Status = LeagueStatus.Published;
    }

    public void Unpublish()
    {
        if (Status != LeagueStatus.Published)
            throw new ConflictException("Снять с публикации можно только опубликованную лигу.");

        Status = LeagueStatus.Draft;
    }

    public void Archive()
    {
        if (Status == LeagueStatus.Archived)
            throw new ConflictException("Лига уже архивирована.");

        Status = LeagueStatus.Archived;
    }

    public void EnsureCanAddTournament()
    {
        if (Status == LeagueStatus.Archived)
            throw new ConflictException("Нельзя добавить турнир в архивированную лигу.");
    }

    /// <summary>Устанавливает или сбрасывает логотип лиги (<paramref name="logoUrl"/> = null — удалить).</summary>
    public void SetLogo(string? logoUrl)
    {
        var normalized = NormalizeOptional(logoUrl);

        if (normalized is { Length: > 500 })
            throw new DomainException("Путь к логотипу не может быть длиннее 500 символов.");

        LogoUrl = normalized;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
