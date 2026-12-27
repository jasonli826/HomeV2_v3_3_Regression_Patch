/* HomeV2 POC v3.4 - materialized metadata query (staging candidate).
   Based on v3.3 Metadata.sql. Preserves source mappings, normalization,
   filters, rank, and approved ID scope. Creates only session-local temp tables.
   Requires DBA approval for tempdb usage and live equivalence/performance tests.
   @ids: JSON GUID array; @terms: JSON array of synonym arrays;
   @filters: JSON object of exact labels; @search: 0 metadata, 1 search. */
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

CREATE TABLE #PocAllowed
(
    idno uniqueidentifier NOT NULL PRIMARY KEY CLUSTERED
);
INSERT INTO #PocAllowed (idno)
SELECT DISTINCT TRY_CONVERT(uniqueidentifier, [value])
FROM OPENJSON(@ids)
WHERE TRY_CONVERT(uniqueidentifier, [value]) IS NOT NULL;

SELECT ch.idno, ch.home_title, ch.orderno, ch.series_id, ch.channel_type, dr.title
INTO #PocChannels
FROM #PocAllowed a
JOIN dbo.t_resource_channel ch ON ch.idno = a.idno AND ch.lms_channel_id = 6
JOIN dbo.dmr_resource dr ON dr.idno = ch.idno;
CREATE CLUSTERED INDEX IX_PocChannels ON #PocChannels (idno);

;WITH RawFields AS
(
    SELECT c.idno, v.field_name, v.field_value
    FROM #PocChannels c
    CROSS APPLY (SELECT SUBSTRING(c.orderno, CHARINDEX(N'_', c.orderno)+1, 4000) AS tail) firstPart
    CROSS APPLY (SELECT firstPart.tail, CHARINDEX(N'_',firstPart.tail) AS second_sep) p
    CROSS APPLY (VALUES
        (N'title', CONVERT(nvarchar(max), c.title)),
        (N'home_title', CONVERT(nvarchar(max), c.home_title)),
        (N'orderno', CONVERT(nvarchar(max), c.orderno)),
        (N'display', CONVERT(nvarchar(max), CASE
            WHEN CHARINDEX(N'_', c.orderno) > 0 AND p.second_sep > 0
            THEN CONCAT(LEFT(p.tail, CASE WHEN p.second_sep > 0 THEN p.second_sep - 1 ELSE 0 END), N' ', COALESCE(c.home_title, c.title))
            ELSE c.orderno END))
    ) v(field_name, field_value)
    UNION ALL
    SELECT a.idno, N'subject', CONVERT(nvarchar(max), s.subject_name)
    FROM #PocAllowed a JOIN dbo.dmr_resource_subject rs ON rs.idno=a.idno
    JOIN dbo.profile_comm_subject s ON s.subject_id=rs.subject_id
    UNION ALL
    SELECT a.idno, N'grade', CONVERT(nvarchar(max), g.grade_name)
    FROM #PocAllowed a JOIN dbo.dna_grade_stream gs ON gs.idno=a.idno
    JOIN dbo.profile_comm_grade g ON g.grade_id=gs.grade_id
    UNION ALL
    SELECT a.idno, N'curriculum', CONVERT(nvarchar(max), c.curriculum_name)
    FROM #PocAllowed a JOIN dbo.dmr_resource_curriculum rc ON rc.idno=a.idno
    JOIN dbo.profile_comm_curriculum c ON c.curriculum_id=rc.curriculum_id
    UNION ALL
    SELECT c.idno, N'series', CONVERT(nvarchar(max), s.series_name)
    FROM #PocChannels c JOIN dbo.profile_comm_series s ON s.series_id=c.series_id
    UNION ALL
    SELECT c.idno, N'type', CONVERT(nvarchar(max), t.channel_type_name)
    FROM #PocChannels c JOIN dbo.t_resource_channel_type t ON t.channel_type=ISNULL(c.channel_type,0)
    UNION ALL
    SELECT a.idno, N'keywords', CONVERT(nvarchar(max), k.terms)
    FROM #PocAllowed a JOIN dbo.t_term_resource_populated k ON k.idno=a.idno
), Fields AS
(
    SELECT DISTINCT idno, field_name COLLATE Latin1_General_100_BIN2 AS field_name,
        LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(REPLACE(field_value,N'#.#',N' '),CHAR(9),N' '),CHAR(10),N' '),CHAR(13),N' '))) COLLATE Latin1_General_100_BIN2 AS field_value
    FROM RawFields WHERE field_value IS NOT NULL AND DATALENGTH(field_value)>0

)
SELECT idno, field_name, field_value
INTO #PocFields
FROM Fields;
CREATE CLUSTERED INDEX IX_PocFields ON #PocFields (idno, field_name);

-- ReadMetadata supplies empty terms and filters. Preserve the original
-- distinct matched-channel semantics without running the search branch.
IF @search = 0
   AND NOT EXISTS (SELECT 1 FROM OPENJSON(@terms))
   AND NOT EXISTS (SELECT 1 FROM OPENJSON(@filters))
BEGIN
    SELECT f.idno, f.field_name, f.field_value
    FROM #PocFields f
    WHERE EXISTS (SELECT 1 FROM #PocChannels c WHERE c.idno = f.idno);
    RETURN;
END;

;WITH SearchFields AS
(
    -- Search-only representation: preserve original field_value for metadata and facets.
    -- Escape the temporary marker first, then collapse any run of spaces without a fixed limit.
    SELECT idno, field_name, field_value,
        REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(field_value, NCHAR(1), N' '), N'-', N' '), N',', N' '), N' ', N' ' + NCHAR(1)), NCHAR(1) + N' ', N''), NCHAR(1), N'') AS series_text
    FROM #PocFields
), MatchedChannels AS
(
    SELECT DISTINCT c.idno
    FROM #PocChannels c
    WHERE NOT EXISTS (
        SELECT 1 FROM OPENJSON(@filters) f
        WHERE NOT EXISTS (SELECT 1 FROM #PocFields m WHERE m.idno=c.idno AND m.field_name=f.[key] COLLATE Latin1_General_100_BIN2 AND m.field_value=f.[value] COLLATE Latin1_General_100_BIN2)
    ) AND NOT EXISTS (
        SELECT 1 FROM OPENJSON(@terms) t
        WHERE NOT EXISTS (SELECT 1 FROM SearchFields m CROSS JOIN OPENJSON(t.[value]) alt
            WHERE m.idno=c.idno AND PATINDEX(N'%[^a-z0-9]' + alt.[value] + N'[^a-z0-9]%', (N' ' + LOWER((CASE WHEN alt.[value] IN (N'my pals', N'my pals are here') THEN m.series_text ELSE m.field_value END) COLLATE Latin1_General_100_CI_AS) + N' ') COLLATE Latin1_General_100_BIN2)>0)
    )
)
SELECT f.idno, f.field_name, f.field_value
FROM #PocFields f JOIN MatchedChannels m ON m.idno=f.idno
WHERE @search=0
UNION ALL
SELECT m.idno, N'_rank', CONVERT(nvarchar(max), (
    SELECT COUNT(*) FROM OPENJSON(@terms) t
    WHERE EXISTS (SELECT 1 FROM SearchFields f CROSS JOIN OPENJSON(t.[value]) alt
        WHERE f.idno=m.idno AND f.field_name=N'title' AND PATINDEX(N'%[^a-z0-9]' + alt.[value] + N'[^a-z0-9]%', (N' ' + LOWER((CASE WHEN alt.[value] IN (N'my pals', N'my pals are here') THEN f.series_text ELSE f.field_value END) COLLATE Latin1_General_100_CI_AS) + N' ') COLLATE Latin1_General_100_BIN2)>0)
)) FROM MatchedChannels m WHERE @search=1;
