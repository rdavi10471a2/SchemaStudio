-- =============================================================================
-- RETIRED (archived 2026-11-18) -- V1 "SQL-DB hub" (Fabric SQL DB medallion) per-table control rows.
--
-- Superseded by the V2 lakehouse path: the SQL-DB bronze/silver/gold proc/table logic now lives
-- entirely in the generated lakehouse notebook + Fabric pipeline, so this control table is no longer
-- read or written by any current code. Exclusive to V1 (PipelineManager); V2 (PipelineManagerV2)
-- never touches it. Kept here only as a recreate script in case V1 is reloaded.
--
-- Dependencies when recreating: create _Pipeline_FSQL FIRST (parent) and _ExcedeETLTable must exist
-- (FK on TableId). When DROPPING, drop THIS table first -- it FKs both _Pipeline_FSQL and
-- _ExcedeETLTable, so it must go before _Pipeline_FSQL and before any _ExcedeETLTable row deletes.
-- =============================================================================
USE [VVG_Bronze]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

CREATE TABLE [dbo].[_PipelineTable_FSQL](
	[PipelineTableId] [int] IDENTITY(1,1) NOT NULL,
	[PipelineId] [int] NOT NULL,
	[GroupSeq] [int] NOT NULL,
	[Enabled] [bit] NOT NULL,
	[AllTime] [bit] NOT NULL,
	[FromDate] [date] NULL,
	[TableId] [int] NOT NULL,
 CONSTRAINT [PK_PipelineTable_FSQL] PRIMARY KEY CLUSTERED 
(
	[PipelineTableId] ASC
)WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [PRIMARY],
 CONSTRAINT [UQ__PipelineTable_FSQL__Pipeline_Table] UNIQUE NONCLUSTERED 
(
	[PipelineId] ASC,
	[TableId] ASC
)WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [PRIMARY]
) ON [PRIMARY]
GO

ALTER TABLE [dbo].[_PipelineTable_FSQL] ADD  CONSTRAINT [DF_PipelineTable_FSQL_GroupSeq]  DEFAULT ((0)) FOR [GroupSeq]
GO

ALTER TABLE [dbo].[_PipelineTable_FSQL] ADD  CONSTRAINT [DF_PipelineTable_FSQL_Enabled]  DEFAULT ((1)) FOR [Enabled]
GO

ALTER TABLE [dbo].[_PipelineTable_FSQL] ADD  CONSTRAINT [DF_PipelineTable_FSQL_AllTime]  DEFAULT ((0)) FOR [AllTime]
GO

ALTER TABLE [dbo].[_PipelineTable_FSQL]  WITH CHECK ADD  CONSTRAINT [FK__PipelineTable_FSQL__ExcedeETLTable] FOREIGN KEY([TableId])
REFERENCES [dbo].[_ExcedeETLTable] ([TableId])
GO

ALTER TABLE [dbo].[_PipelineTable_FSQL] CHECK CONSTRAINT [FK__PipelineTable_FSQL__ExcedeETLTable]
GO

ALTER TABLE [dbo].[_PipelineTable_FSQL]  WITH CHECK ADD  CONSTRAINT [FK_PipelineTable_FSQL_Pipeline] FOREIGN KEY([PipelineId])
REFERENCES [dbo].[_Pipeline_FSQL] ([PipelineId])
GO

ALTER TABLE [dbo].[_PipelineTable_FSQL] CHECK CONSTRAINT [FK_PipelineTable_FSQL_Pipeline]
GO
