--job1
DECLARE
    @startTime        DATETIME2(3) = '2026-03-01',
    @endTime          DATETIME2(3) = '2026-03-02',
    @CompanyId        SMALLINT     = NULL,
    @BusinessUnitId   SMALLINT     = NULL,
    @Granularity      TINYINT      = 3,
    @exist            VARCHAR(20)  = 'update';

EXEC [ia].[ETL_AgentPerformance_Insert]
    @JsonData,
    @startTime,
    @endTime,
    @CompanyId,
    @BusinessUnitId,
    @Granularity,
    @exist;