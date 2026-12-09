using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace SqliteDataAccessLayer
{
	public static class SqlStrings
	{
		public static string SelectPrevalenceCount =
            "SELECT [PrevalenceCount] FROM [FileProperties] WHERE [SHA256] = @SHA256 AND [MFTNumber] = @MFTNumber AND [SequenceNumber] = @SequenceNumber";

		public static string UpdatePrevalenceCount =
            "UPDATE [FileProperties] SET [PrevalenceCount] = {0} WHERE [SHA256] = @SHA256 AND [MFTNumber] = @MFTNumber AND [SequenceNumber] = @SequenceNumber";

		public static string InsertInto =
		   "INSERT INTO [FileProperties] ({0},[PrevalenceCount],[DateSeen]) VALUES ({1},1,date('now'))";

		public static string SelectYaraRules =
            "SELECT [YaraRulesMatched] FROM [FileProperties] WHERE [SHA256] = @SHA256 AND [MFTNumber] = @MFTNumber AND [SequenceNumber] = @SequenceNumber AND [YaraRulesMatched] IS NOT NULL LIMIT 1";

		public static string UpdateYaraRules =
            "UPDATE [FileProperties] SET [YaraRulesMatched] = {0} WHERE [SHA256] = @SHA256 AND [MFTNumber] = @MFTNumber AND [SequenceNumber] = @SequenceNumber";

		#region Create Table Script

		public static string CreateTable =
$@"
CREATE TABLE [FileProperties] (
    [MFTNumber]          BIGINT         NOT NULL,
    [SequenceNumber]     INT            NOT NULL,
    [SHA256]             TEXT           NOT NULL,

    [FullPath]           TEXT           NULL,
    [Length]             BIGINT         NULL,
    [FileOwner]          TEXT           NULL,
    [Attributes]         TEXT           NULL,

    [IsExe]              BIT            NULL,
    [IsDll]              BIT            NULL,
    [IsDriver]           BIT            NULL,
    [BinaryType]         INT            NULL,
    [IsSigned]           BIT            NULL,
    [IsSignatureValid]   BIT            NULL,
    [IsValidCertChain]   BIT            NULL,
    [IsTrusted]          BIT            NULL,
    [ImpHash]            TEXT           NULL,
    [MD5]                TEXT           NULL,
    [SHA1]               TEXT           NULL,
    [CompileDate]        DATETIME2 (7)  NULL,

    [MimeType]           TEXT           NULL,
    [InternalName]       TEXT           NULL,
    [ProductName]        TEXT           NULL,
    [OriginalFileName]   TEXT           NULL,
    [FileVersion]        TEXT           NULL,
    [FileDescription]    TEXT           NULL,
    [Copyright]          TEXT           NULL,
    [Company]            TEXT           NULL,
    [Language]           TEXT           NULL,

    [Trademarks]         TEXT           NULL,
    [Project]            TEXT           NULL,
    [ApplicationName]    TEXT           NULL,
    [Comment]            TEXT           NULL,
    [Title]              TEXT           NULL,
    [Link]               TEXT           NULL,
    [ProviderItemID]     TEXT           NULL,

    [ComputerName]       TEXT           NULL,
    [DriveLetter]        CHAR           NULL,
    [DirectoryLocation]  TEXT           NULL,
    [Filename]           TEXT           NULL,
    [Extension]          TEXT           NULL,

    [CertSubject]        TEXT           NULL,
    [CertIssuer]         TEXT           NULL,
    [CertSerialNumber]   TEXT           NULL,
    [CertThumbprint]     TEXT           NULL,
    [CertNotBefore]      TEXT           NULL,
    [CertNotAfter]       TEXT           NULL,

    [PrevalenceCount]    INT            NULL,
    [Entropy]            FLOAT (53)     NULL,
    [YaraRulesMatched]   TEXT NULL,

    [DateSeen]           DATETIME2 (7)  NOT NULL,
    [MftTimeAccessed]    DATETIME2 (7)  NULL,
    [MftTimeCreation]    DATETIME2 (7)  NULL,
    [MftTimeModified]    DATETIME2 (7)  NULL,
    [MftTimeMftModified] DATETIME2 (7)  NULL,
    [CreationTime]       DATETIME2 (7)  NULL,
    [LastAccessTime]     DATETIME2 (7)  NULL,
    [LastWriteTime]      DATETIME2 (7)  NULL,

    CONSTRAINT [PK_FileProperties] PRIMARY KEY ([MFTNumber], [SequenceNumber], [SHA256])
);
";
		#endregion

	}
}
