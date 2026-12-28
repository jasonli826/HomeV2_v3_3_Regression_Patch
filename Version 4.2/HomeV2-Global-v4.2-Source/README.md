# HomeV2 Global v4.2 | Combined catalogue update

All three searches and Sync now read the same global library. No school ID, user ID or region is requested. The application is for authorized internal evaluators with full catalogue access. Keep it on localhost on a restricted machine. Do not expose the host through an anonymous website or proxy. Production entitlements and the original user-specific SQL procedure are untouched.

## Upgrade an existing Global v4.2 installation

1. Stop the old host with Ctrl+C. Pause any scheduled Sync during the folder swap. Back up the old folder, including Sync\sync.json. Extract the entire runtime to a clean folder. Keep the old installation for rollback. The launcher alone cannot update the host.
2. The index remains homev2-library-compare-poc-global-v4. Reuse the existing global index and catalogue procedure. No SQL change, index deletion or rebuild is needed for this patch. An empty or missing index needs the initial load below.
3. For the manual staging session, keep the PowerShell managed identity that could read Key Vault and the Azure CLI account that could read Search. The supplied Sync\sync.json uses Environment with writes disabled. Do not overwrite a working scheduled configuration without reviewing its credentials and limits.
4. In the working PowerShell session run these commands individually. Use the certificate exception only where already approved for staging. Otherwise omit that flag throughout.

```powershell
Set-Location 'D:\Application\HomeV2POC_Global'
.\Start-HomeV2-POC.ps1 -DryRun -AllowUntrustedCertificate
.\Start-HomeV2-POC.ps1 -VerifyOnly -AllowUntrustedCertificate
.\Start-HomeV2-POC.ps1 -FastStart -AllowUntrustedCertificate
```

If the preview reports a missing index, stop before verification and follow First load. Review discrepancies before authorizing updates. For a new session on the approved VM, select the system identity for Key Vault. Sign in to the CLI separately for Search if needed.

```powershell
Connect-AzAccount -Identity -Subscription 'MCE AzureSub01' -Scope Process
az login
az account set --subscription "MCE AzureSub01"
```

Open http://localhost:8765/ on the VM and refresh the page. The header should show the global SQL count from the preview. The earlier 3,848 is an observation, never a hard-coded target. Search K, Kindergarten 2, Grade 1, pri 1, sec 1, MPAH and pupil book 1a. Check the actual channel IDs and filters.

## Comparison semantics

The old Table stored procedure requires a user. A is now labelled Global SQL Search. It uses a parameterized literal phrase on title, home title or order number. B uses enhanced SQL and C uses Azure search. All use shared grade, level, subject, book type and explicit filter constraints. A grade-only query checks eligible IDs without requiring the grade text in titles. Kindergarten 2 maps to K across the catalogue. Numeric grade 2 stays separate. A generic Grade 1 includes Primary 1 and Grade 1, while pri 1 stays specific. Qualified secondary years remain distinct. Phrase, synonym and ranking behaviour can produce different hit lists.

The host reads the same 500-row SQL catalogue pages as Sync and verifies all SQL documents against Search. Azure-only IDs cannot enter the results. Use the Sync preview to detect extra Azure documents. The host limit is 100,000 channels. Large live runs may require tuning and SQL load testing.

## Build or deploy

- Source package. Back up the current working tree. Replace the five corresponding project directories under src and the startup script. Keep your existing solution, tests and other projects. If needed, add the existing src/HomeV2.Search.Sync/HomeV2.Search.Sync.csproj to your solution. The original test Program.cs is untouched. Use VS 2022, .NET Framework 4.7 and C# 7.3. Build the host and sync projects with package restore. For source execution add -Configuration Release to each script command after building Release. Edit the output sync.json under src/HomeV2.Search.Sync/bin/Release/net47. A rebuild can overwrite it.
- Runtime package. Extract to a fresh private directory on the staging VM. The host and startup script belong together. Keep the Sync and Web subfolders. Edit Sync/sync.json. Omit -Configuration. The included binaries were built using the .NET SDK and Roslyn against .NET Framework 4.7 reference assemblies. Rebuild in Visual Studio for your normal Windows release process.
- Both packages use the existing staging SQL server, Key Vault and mceduhub-ai-search-test service. Confirm private network and DNS access. Verify capacity for one index and one synonym map before creation. An earlier screenshot showed 3/3 indexes. If still full, arrange capacity first. No v3 resources will be overwritten or deleted.

## SQL and access

1. Run Database/Check_Catalogue.sql. Confirm with the data owner that every eligible main channel may be uploaded across all schools. This includes all schools matching the SQL criteria. The selection uses lms_channel_id = 6 with a resource and at least one subject. It can include expired items, samples and teacher resources. It excludes other channel families. There is no independent check of publication status. Only the ten metadata fields in Metadata.sql and the channel GUID enter the index. Review free text before approval.
2. Review any existing procedure of the same name and save its definition first. Deploy Database/s_src_get_library_search_index_data.sql in staging. Run Database/Validate_Catalogue.sql in a fresh SSMS window. This checks paging against the selection rule. The old user procedure, tables and triggers are unchanged. SQL Server must support CREATE OR ALTER and OPENJSON (compatibility level 130 or higher).
3. Grant the sync reader EXECUTE on the new procedure and SELECT on the tables in the embedded Metadata.sql. The host needs the same catalogue EXECUTE and metadata SELECT access. Enforce read-only database permissions. Verify Search access to read schema, synonym map and documents. The initial operator also needs resource creation and document writes. The scheduled account needs document writes and no resource creation. Limit service access to trusted operators because direct index readers can see the entire catalogue.
4. Optional ManagedIdentity uses the Azure VM system identity for Search and the two existing Key Vault SQL secrets. For manual use, keep Environment in the deployed sync.json. The launcher supplies the Azure CLI renewal settings for the sync run. A direct Environment launch with only a bearer token cannot renew it. Use managed identity for long jobs. The web host uses the existing PowerShell and CLI sessions in either case. Prefer a trusted SQL certificate. Only on approved staging, append -AllowUntrustedCertificate to the relevant command for the temporary exception. Encryption remains enabled.

## First load from the deployment directory

Run a read-only preview with the shipped settings.

    .\Start-HomeV2-POC.ps1 -DryRun

Review the SQL count and the intended target homev2-library-compare-poc-global-v4. If approved, set AllowCreate and AllowUpload to true in the deployed sync.json. The following command creates missing resources and loads the catalogue without starting the web host or asking for IDs.

    .\Start-HomeV2-POC.ps1 -InitializeIndex -ApproveMetadataUpload -NoServe

Use -InitializeIndex alone for schema creation only. Set AllowCreate back to false after the first load. Keep AllowUpload true only for an authorized update job. The default initial limit is 100000 documents. The regular change limit is 250 new or changed documents per run. Adjust only after checking the preview. Initialization can resume missing documents but stops on changed existing documents.

## Updates and scheduling

    .\Start-HomeV2-POC.ps1 -DryRun
    .\Start-HomeV2-POC.ps1 -Sync -ApproveMetadataUpload

Only after the VM identity has been granted and tested for both Search and Key Vault, select ManagedIdentity in the scheduled configuration and schedule Sync\HomeV2.Search.Sync.exe with argument --sync in Windows Task Scheduler on one VM. Use the Sync directory as Start in. Do not overlap runs. Start hourly and check duration and SQL load before shortening the interval. The console defaults to --dry-run. Logs are under Sync/Logs. Allow write access there. Codes are 0 success, 1 failure, 2 review required, 3 overlapping or interrupted run, 64 invalid arguments.

Every run compares all SQL pages. Page signatures detect changes between planning and upload. Writes replace only new or changed documents. The job verifies after writing. If a later page fails, earlier batches may already be committed. Preview again before retrying. Azure-only rows stop updates for review. No automatic deletion takes place. Resolve stale documents under your approved retention process and rerun. SQL authorization still controls visibility.

## Verify and start the host

    .\Start-HomeV2-POC.ps1 -VerifyOnly
    .\Start-HomeV2-POC.ps1 -FastStart

Use Ctrl+C to stop. Recheck the preview if catalogue verification fails.

## Repeat offline checks and rollback

From a VS developer prompt in the source root run the following commands.

    msbuild Checks\HomeV2.GlobalChecks.csproj /restore /p:Configuration=Release
    Checks\bin\Release\net47\HomeV2.GlobalChecks.exe

The checks use synthetic records and simulated HTTP. See TEST-RESULTS.txt. Live SQL permissions, execution plans, Azure capacity, private connectivity, Windows startup and search relevance still require staging checks.

To roll back, stop the host and scheduled job, then restore the saved application directory and matching configuration. Leave the index intact.

