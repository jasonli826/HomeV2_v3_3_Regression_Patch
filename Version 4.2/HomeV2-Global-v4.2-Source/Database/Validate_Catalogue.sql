USE [SchoolDNA60];
GO
-- Compare the deployed procedure with the planned set using temporary tables only.
-- Run during a quiet window. Concurrent changes can cause differences.
SET NOCOUNT ON;
CREATE TABLE #Page (channel_id uniqueidentifier PRIMARY KEY);
CREATE TABLE #Seen (channel_id uniqueidentifier PRIMARY KEY);
DECLARE @AfterId uniqueidentifier = NULL, @Rows int, @PageSize int = 500;
WHILE 1=1
BEGIN
    TRUNCATE TABLE #Page;
    INSERT INTO #Page(channel_id)
    EXEC dbo.s_src_get_library_search_index_data @AfterId=@AfterId,@PageSize=@PageSize;
    SELECT @Rows=COUNT(*) FROM #Page;
    IF @Rows=0 BREAK;
    IF @Rows>@PageSize OR EXISTS (SELECT 1 FROM #Page WHERE channel_id<=@AfterId)
        THROW 51002, 'Page or cursor error.', 1;
    INSERT INTO #Seen SELECT channel_id FROM #Page;
    SELECT TOP (1) @AfterId=channel_id FROM #Page ORDER BY channel_id DESC;
END;
SELECT ch.idno INTO #Expected FROM dbo.t_resource_channel ch
JOIN dbo.dmr_resource r ON r.idno=ch.idno
WHERE ch.lms_channel_id=6 AND EXISTS(SELECT 1 FROM dbo.dmr_resource_subject s WHERE s.idno=ch.idno);
SELECT (SELECT COUNT_BIG(*) FROM #Expected) AS Expected, (SELECT COUNT_BIG(*) FROM #Seen) AS Loaded;
IF NOT EXISTS (SELECT 1 FROM #Seen)
OR EXISTS (SELECT idno FROM #Expected EXCEPT SELECT channel_id FROM #Seen)
OR EXISTS (SELECT channel_id FROM #Seen EXCEPT SELECT idno FROM #Expected)
    THROW 51003, 'Empty or inconsistent catalogue. Check data and rerun before upload.', 1;
DROP TABLE #Expected, #Seen, #Page;
GO
