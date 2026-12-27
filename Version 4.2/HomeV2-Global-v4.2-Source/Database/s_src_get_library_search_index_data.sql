USE [SchoolDNA60];
GO
-- Deploy once in staging. Review eligibility and grant EXECUTE to the sync reader only.
-- Same main-library joins as the Table SP. No school, teacher, ACL or personal data.
-- Expired and sample rows are not implicitly excluded by the supplied Table SP.
CREATE OR ALTER PROCEDURE dbo.s_src_get_library_search_index_data
    @AfterId uniqueidentifier = NULL,
    @PageSize int = 500
AS
BEGIN
    SET NOCOUNT ON;
    IF @PageSize IS NULL OR @PageSize NOT BETWEEN 1 AND 1000
        THROW 51001, 'Page size must be between 1 and 1000.', 1;

    SELECT TOP (@PageSize) ch.idno AS channel_id
    FROM dbo.t_resource_channel AS ch
    INNER JOIN dbo.dmr_resource AS r ON r.idno = ch.idno
    WHERE ch.lms_channel_id = 6
      AND (@AfterId IS NULL OR ch.idno > @AfterId)
      AND EXISTS (SELECT 1 FROM dbo.dmr_resource_subject AS s WHERE s.idno = ch.idno)
    ORDER BY ch.idno
    OPTION (RECOMPILE);
END;
GO
