USE [SchoolDNA60];
GO
-- Read-only pre-deployment inventory. Compare the grand total with dry run SQL.
SELECT ch.channel_type, COUNT_BIG(*) AS Candidates,
       SUM(CONVERT(bigint,CASE WHEN r.expiry_date < GETDATE() THEN 1 ELSE 0 END)) AS PastExpiry,
       COUNT(DISTINCT r.school_id) AS OwningSchools
FROM dbo.t_resource_channel ch
INNER JOIN dbo.dmr_resource r ON r.idno=ch.idno
WHERE ch.lms_channel_id=6
AND EXISTS (SELECT 1 FROM dbo.dmr_resource_subject s WHERE s.idno=ch.idno)
GROUP BY GROUPING SETS ((ch.channel_type),());
GO
