# HomeV2 shared library search v4

This is a staging POC. The sync console reads the full main-library catalogue and pushes metadata to one Azure AI Search index. It needs no school, user or region. It does not create an Azure-managed indexer. The web host still needs an approved test account. Each process serves one identity. Keep it on localhost. Do not expose a fixed test account through an anonymous proxy.

## Build or deploy

- Source package. Back up the current working tree. Replace the five corresponding project directories under src and the startup script. Keep your existing solution, tests and other projects. If needed, add the existing src/HomeV2.Search.Sync/HomeV2.Search.Sync.csproj to your solution. The original test Program.cs is untouched. Use VS 2022, .NET Framework 4.7 and C# 7.3. Build the host and sync projects with package restore. For source execution add -Configuration Release to each script command after building Release. Edit the output sync.json under src/HomeV2.Search.Sync/bin/Release/net47. A rebuild can overwrite it.
- Runtime package. Extract to a fresh private directory on the staging VM. The host and startup script belong together. Keep the Sync and Web subfolders. Edit Sync/sync.json. Omit -Configuration. The included binaries were built using the .NET SDK and Roslyn against .NET Framework 4.7 reference assemblies. Rebuild in Visual Studio for your normal Windows release process.
- Both packages use the existing staging SQL server, Key Vault and mceduhub-ai-search-test service. Confirm private network and DNS access. Verify capacity for one index and one synonym map before creation. An earlier screenshot showed 3/3 indexes. If still full, arrange capacity first. No v3 resources will be overwritten or deleted.

## SQL and access

1. Run Database/Check_Catalogue.sql. Confirm with the data owner that every eligible main channel may be uploaded across all schools. This includes all schools matching the SQL criteria. The selection uses lms_channel_id = 6 with a resource and at least one subject. It can include expired items, samples and teacher resources. It excludes other channel families. There is no independent check of publication status. Only the ten metadata fields in Metadata.sql and the channel GUID enter the index. Review free text before approval.
2. Review any existing procedure of the same name and save its definition first. Deploy Database/s_src_get_library_search_index_data.sql in staging. Run Database/Validate_Catalogue.sql in a fresh SSMS window. This checks paging against the selection rule. The old user procedure, tables and triggers are unchanged. SQL Server must support CREATE OR ALTER and OPENJSON (compatibility level 130 or higher).
3. Grant the sync reader EXECUTE on the new procedure and SELECT on the tables in the embedded Metadata.sql. The host needs the existing Table procedure, metadata SELECT and school/user lookup. Enforce read-only database permissions. Verify Search access to read schema, synonym map and documents. The initial operator also needs resource creation and document writes. The scheduled account needs document writes and no resource creation. Limit service access to trusted operators because direct index readers can see the entire catalogue.
4. Default ManagedIdentity uses the Azure VM system identity for Search and the two existing Key Vault SQL secrets. For manual use with the existing Azure CLI and Az PowerShell sign-ins, set Authentication to Environment in the deployed sync.json and use the script. The launcher supplies the Azure CLI renewal settings for the sync run. A direct Environment launch with only a bearer token cannot renew it. Use managed identity for long jobs. The web host uses the existing PowerShell and CLI sessions in either case. Prefer a trusted SQL certificate. Only on approved staging, append -AllowUntrustedCertificate to the relevant command for the temporary exception. Encryption remains enabled.

## First load from the deployment directory

Run a read-only preview with the shipped settings.

    .\Start-HomeV2-POC.ps1 -DryRun

Review the SQL count and the intended target homev2-library-compare-poc-global-v4. If approved, set AllowCreate and AllowUpload to true in the deployed sync.json. The following command creates missing resources and loads the catalogue without starting the web host or asking for IDs.

    .\Start-HomeV2-POC.ps1 -InitializeIndex -ApproveMetadataUpload -NoServe

Use -InitializeIndex alone for schema creation only. Set AllowCreate back to false after the first load. Keep AllowUpload true only for an authorized update job. The default initial limit is 100000 documents. The regular change limit is 250 new or changed documents per run. Adjust only after checking the preview. Initialization can resume missing documents but stops on changed existing documents.

## Updates and scheduling

    .\Start-HomeV2-POC.ps1 -DryRun
    .\Start-HomeV2-POC.ps1 -Sync -ApproveMetadataUpload

With ManagedIdentity, schedule Sync\HomeV2.Search.Sync.exe with argument --sync in Windows Task Scheduler on one VM. Use the Sync directory as Start in. Do not overlap runs. Start hourly and check duration and SQL load before shortening the interval. The console defaults to --dry-run. Logs are under Sync/Logs. Allow write access there. Codes are 0 success, 1 failure, 2 review required, 3 overlapping or interrupted run, 64 invalid arguments.

Every run compares all SQL pages. Page signatures detect changes between planning and upload. Writes replace only new or changed documents. The job verifies after writing. If a later page fails, earlier batches may already be committed. Preview again before retrying. Azure-only rows stop updates for review. No automatic deletion takes place. Resolve stale documents under your approved retention process and rerun. SQL authorization still controls visibility.

## Verify and start the host

    .\Start-HomeV2-POC.ps1 -VerifyOnly
    .\Start-HomeV2-POC.ps1 -FastStart

Only one global target exists. No region argument or default teacher is used. The host reads POC_SCHOOL_ID and POC_USER_ID or prompts for the approved test identity. You can also pass both -SchoolId and -UserId together. SQL validates the pairing and determines grade rules from the school template. No identity is needed for catalogue operations. Each web process serves one account with 1 to 5000 authorized channels. This limit does not cap the global catalogue. Stop the host with Ctrl+C before switching accounts. Open http://localhost:8765/ on the same machine.

Check the three result lists by channel ID against SQL for teachers from different school templates and a restricted student. Include K, pupil book 1a, MPAH and a deliberately unauthorized book. Test a permission removal and an authorized metadata update followed by sync. A missing or changed authorized document blocks comparison until resolved. Equal counts alone do not prove correct search results.

## Repeat offline checks and rollback

From a VS developer prompt in the source root run the following commands.

    msbuild Checks\HomeV2.GlobalChecks.csproj /restore /p:Configuration=Release
    Checks\bin\Release\net47\HomeV2.GlobalChecks.exe

The checks use synthetic records and simulated HTTP. See TEST-RESULTS.txt. Live SQL permissions, execution plans, Azure capacity, private connectivity, Windows startup and search relevance still require staging checks.

To roll back, stop the scheduled job and host, restore the previous application directory and launch its original script with the matching regional identity. Leave the v4 resources untouched for review. Restore any pre-existing SQL procedure definition if it was replaced.

## Release 4.2

Replace the launcher and host together. Remove the old region parameter from saved startup commands. Existing global v4 installations need no reindex for this update.

## Previous release 4.1

The v4 index name and schema stay unchanged. Replace the host, web assets, sync console and libraries together. Review your deployed sync.json before replacing it. The package defaults to disabled writes.

- The page now refreshes the count and dropdowns using each verified comparison. A failed comparison clears old data and rechecks access.
- The host rejects invalid JSON media types. The console preserves date-like secret values as strings and can use the host's CLI token renewal logic. SQL secrets and write flags are excluded from the renewal process.
- The expanded checks cover exact pupil book volumes, conflicting grades, MPAH expansion, restart after a partial initial upload, SQL changes during writes and unsafe continuation destinations.
- Run the staging checks listed above before enabling scheduled updates. Bulk approval includes the entire selected main-library catalogue. Direct access to the global index must remain restricted.
