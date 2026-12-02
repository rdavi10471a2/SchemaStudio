-- =============================================================================
-- RETIRED (archived 2026-11-18) -- V1 "SQL-DB hub" (Fabric SQL DB medallion) pipeline table.
--
-- Superseded by the V2 lakehouse path: the SQL-DB bronze/silver/gold proc/table logic now lives
-- entirely in the generated lakehouse notebook + Fabric pipeline, so this control table is no longer
-- read or written by any current code. Exclusive to V1 (PipelineManager); V2 (PipelineManagerV2)
-- never touches it. Kept here only as a recreate script in case V1 is reloaded.
--
-- Parent of _PipelineTable_FSQL -- create this table FIRST when recreating, and DROP it LAST
-- (drop _PipelineTable_FSQL before this one, since the child FKs back to it).
-- =============================================================================
USE [VVG_Bronze]
GO

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

CREATE TABLE [dbo].[_Pipeline_FSQL](
	[PipelineId] [int] IDENTITY(1,1) NOT NULL,
	[PipelineName] [varchar](200) NOT NULL,
	[WorkspaceName] [varchar](200) NULL,
	[RunSeq] [int] NOT NULL,
	[Enabled] [bit] NOT NULL,
 CONSTRAINT [PK_Pipeline_FSQL] PRIMARY KEY CLUSTERED 
(
	[PipelineId] ASC
)WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF) ON [PRIMARY]
) ON [PRIMARY]
GO

ALTER TABLE [dbo].[_Pipeline_FSQL] ADD  CONSTRAINT [DF_Pipeline_FSQL_RunSeq]  DEFAULT ((0)) FOR [RunSeq]
GO

ALTER TABLE [dbo].[_Pipeline_FSQL] ADD  CONSTRAINT [DF_Pipeline_FSQL_Enabled]  DEFAULT ((1)) FOR [Enabled]
GO
