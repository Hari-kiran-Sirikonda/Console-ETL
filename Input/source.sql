--Job1
Declare 
	 @startTime			DATETIME2 (3) = '2026-03-01'
	,@endTime			DATETIME2 (3) = '2026-03-02'
	,@CompanyId			smallint = NULL
	,@BusinessUnitId	smallint = NULL
	,@Granularity       TINYINT  =	3
 
Exec [ia].[ETL_AgentPerformance_select] @startTime, @endTime, @CompanyId, @BusinessUnitId, @Granularity