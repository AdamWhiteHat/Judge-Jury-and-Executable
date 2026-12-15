/*
IDEA: Every IIS application pool runs as its own virtual account, IIS APPPOOL\<pool>, and owns every file its
worker process (w3wp.exe) creates. Listing the files a pool owns shows what the web application wrote to disk.
On a healthy server that is ASP.NET's compile cache (Temporary ASP.NET Files), the pool's profile (C:\Users\<pool>)
and IIS's static compression cache (inetpub\temp\IIS Temporary Compressed Files\<pool>). A page or script the pool
owns in the site's own folders (.aspx, .ashx, .asmx, .config), or an .exe or .dll it owns outside the compile cache,
is worth a look: a web shell or tool written through the application.

The pool names come from IIS's built-in pools, the per-pool folders under C:\inetpub\temp\appPools, and whoever owns
ASP.NET's compile cache. The owner is matched as the bare pool name and as IIS APPPOOL\<pool>. A pool configured to
run as SYSTEM, NETWORK SERVICE or a domain account writes as that account, so add it to the list.
Scan with all files included (console: -fm:*), since web shells are not executables.
For JJE's SQL Server output. The SQLite version is "IIS worker files (SQLite).sql".
*/

SELECT
    [FileOwner],
    [FullPath],
    [Length],
    CAST(CASE WHEN [IsExe] = 1 OR [IsDll] = 1 OR [IsDriver] = 1 THEN 1 ELSE 0 END AS BIT) AS [IsPE],
    [IsSigned],
    [IsTrusted],
    [MftTimeCreation],
    [MftTimeModified],
    [SHA256]
FROM [FileProperties]
WHERE LOWER(REPLACE([FileOwner], 'IIS APPPOOL\', '')) IN (
        -- IIS's built-in pool names
        SELECT LOWER([Name]) FROM (VALUES ('DefaultAppPool'), ('.NET v4.5'), ('.NET v4.5 Classic'), ('.NET v2.0'),
                                          ('.NET v2.0 Classic'), ('Classic .NET AppPool')) AS [BuiltIn] ([Name])
        UNION
        -- every pool with a config folder: C:\inetpub\temp\appPools\<pool>\...
        SELECT LOWER(CASE WHEN CHARINDEX('\', [Rest]) > 0 THEN LEFT([Rest], CHARINDEX('\', [Rest]) - 1) ELSE [Rest] END)
        FROM (SELECT SUBSTRING([DirectoryLocation], 26, 4000) AS [Rest] FROM [FileProperties]
              WHERE [DirectoryLocation] LIKE 'C:\inetpub\temp\appPools\_%') AS [PoolFolders]
        UNION
        -- whoever owns ASP.NET's compile cache (a pool's identity), other than the usual accounts
        SELECT LOWER([FileOwner]) FROM [FileProperties]
        WHERE [FullPath] LIKE '%\Temporary ASP.NET Files\%'
          AND [FileOwner] NOT IN ('', 'SYSTEM', 'Administrators', 'TrustedInstaller', 'NETWORK SERVICE', 'LOCAL SERVICE')
          AND [FileOwner] NOT LIKE '%\%')
ORDER BY [FileOwner], [FullPath]
