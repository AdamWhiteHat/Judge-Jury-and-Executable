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
For JJE's SQLite output (console -ol:). The SQL Server version is "IIS worker files (SQL Server).sql".
*/

SELECT FileOwner,
       FullPath,
       Length,
       (IsExe OR IsDll OR IsDriver) AS IsPE,
       IsSigned,
       IsTrusted,
       MftTimeCreation,
       MftTimeModified,
       SHA256
FROM FileProperties
WHERE lower(replace(FileOwner, 'IIS APPPOOL\', '')) IN (
        -- IIS's built-in pool names
        SELECT lower(column1) FROM (VALUES ('DefaultAppPool'), ('.NET v4.5'), ('.NET v4.5 Classic'), ('.NET v2.0'),
                                           ('.NET v2.0 Classic'), ('Classic .NET AppPool'))
        UNION
        -- every pool with a config folder: C:\inetpub\temp\appPools\<pool>\...
        SELECT lower(CASE WHEN instr(rest, '\') > 0 THEN substr(rest, 1, instr(rest, '\') - 1) ELSE rest END)
        FROM (SELECT substr(DirectoryLocation, 26) AS rest FROM FileProperties
              WHERE DirectoryLocation LIKE 'C:\inetpub\temp\appPools\_%')
        UNION
        -- whoever owns ASP.NET's compile cache (a pool's identity), other than the usual accounts
        SELECT lower(FileOwner) FROM FileProperties
        WHERE FullPath LIKE '%\Temporary ASP.NET Files\%'
          AND FileOwner NOT IN ('', 'SYSTEM', 'Administrators', 'TrustedInstaller', 'NETWORK SERVICE', 'LOCAL SERVICE')
          AND FileOwner NOT LIKE '%\%')
ORDER BY FileOwner, FullPath;
