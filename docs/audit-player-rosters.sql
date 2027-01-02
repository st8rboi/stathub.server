BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;

SELECT current_database(), current_timestamp,
 (SELECT count(*) FROM players.players) AS players,
 (SELECT count(*) FROM rosters.player_registrations) AS registrations;

-- Кандидаты на дубли. Одинаковое ФИО без даты рождения требует ручной сверки.
WITH p AS (
 SELECT *, replace(lower(trim(regexp_replace("FullName", '[[:space:]]+', ' ', 'g'))),'ё','е') AS fio
 FROM players.players
)
SELECT a.fio, a."Id", a."BirthDate", b."Id" AS other_id, b."BirthDate" AS other_birth,
       a."BirthDate" = b."BirthDate" AS same_birth_date
FROM p a JOIN p b ON a.fio=b.fio AND a."Id"<b."Id"
WHERE a."BirthDate"=b."BirthDate" OR a."BirthDate" IS NULL OR b."BirthDate" IS NULL
ORDER BY same_birth_date DESC NULLS LAST, a.fio;

-- День ухода уже не входит в период заявки. Учитываем и разные дивизионы.
WITH r AS (
 SELECT pr.*, tt."TournamentId", tt."TeamId", tt."DivisionId", t."Name" AS team,
        p."FullName", p."BirthDate",
        replace(lower(trim(regexp_replace(p."FullName", '[[:space:]]+', ' ', 'g'))),'ё','е') AS fio,
        pr."Status"=0 AND tt."Status"=0 AS active
 FROM rosters.player_registrations pr
 JOIN rosters.tournament_teams tt ON tt."Id"=pr."TournamentTeamId"
 LEFT JOIN players.players p ON p."Id"=pr."PlayerId"
 LEFT JOIN teams.teams t ON t."Id"=tt."TeamId"
), pairs AS (
 SELECT a AS x, b AS y,
        a."JoinedOn"<coalesce(b."LeftOn",'infinity'::date)
        AND b."JoinedOn"<coalesce(a."LeftOn",'infinity'::date)
        AND a."JoinedOn"<coalesce(a."LeftOn",'infinity'::date)
        AND b."JoinedOn"<coalesce(b."LeftOn",'infinity'::date) AS overlaps_dates
 FROM r a JOIN r b ON a."TournamentId"=b."TournamentId" AND a."Id"<b."Id"
 AND (a."PlayerId"=b."PlayerId" OR (a.fio=b.fio AND a.fio<>'' AND a."BirthDate"=b."BirthDate"))
)
SELECT tr."Name" AS tournament, (x)."TournamentId",
 (x)."PlayerId"=(y)."PlayerId" AS same_player_id,
 (x)."TeamId"<>(y)."TeamId" AS different_teams,
 (x).active AND (y).active AS both_active, overlaps_dates,
 (x).* , (y).*
FROM pairs LEFT JOIN leagues.tournaments tr ON tr."Id"=(x)."TournamentId"
WHERE overlaps_dates OR ((x).active AND (y).active)
ORDER BY same_player_id DESC, different_teams DESC, both_active DESC, tournament;

-- Нарушения связей, статусов и дат.
SELECT pr.*, tt."TeamId", tt."TournamentId", tt."Status" AS team_status,
 p."Id" IS NULL AS missing_player, tt."Id" IS NULL AS missing_entry,
 t."Id" IS NULL AS missing_team, tr."Id" IS NULL AS missing_tournament
FROM rosters.player_registrations pr
LEFT JOIN players.players p ON p."Id"=pr."PlayerId"
LEFT JOIN rosters.tournament_teams tt ON tt."Id"=pr."TournamentTeamId"
LEFT JOIN teams.teams t ON t."Id"=tt."TeamId"
LEFT JOIN leagues.tournaments tr ON tr."Id"=tt."TournamentId"
WHERE p."Id" IS NULL OR tt."Id" IS NULL OR t."Id" IS NULL OR tr."Id" IS NULL
 OR pr."LeftOn"<pr."JoinedOn" OR (pr."Status"=0)<>(pr."LeftOn" IS NULL)
 OR (pr."Status"=0 AND tt."Status"<>0) OR pr."Status" NOT IN (0,1,2);
ROLLBACK;
