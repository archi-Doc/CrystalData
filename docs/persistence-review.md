# Persistence review

Reviewed on 2026-12-24 with .NET SDK 11.0.101 on Windows x64 and Linux x64 (WSL). The [previous review](#previous-review-2026-10-06) follows.

## Scope

All code of the `CrystalData` project was reviewed after the update to .NET 11 and to the latest packages. The focus was on changes that could be lost by a crash, by a failed read or write, or because the data was changed while it was being saved. Existing commented-out code was preserved.

## Corrections

| Area | Corrected behavior |
| --- | --- |
| Journal replay | Registering a new crystal or losing a journal file no longer prevents the replay of unrelated changes. The replay ends at the position reached before the crash, and the changes made by it are never recorded again. Crystals added after `PrepareAndLoad` are recovered when they are loaded. Positions ahead of a journal that lost its latest records are corrected. |
| Storage points | Changes made after the storage map was saved are recovered, including auxiliary files written later and points that were locked or not saved with the map. A change made during a save is detected, and is saved again or replayed. Data embedded in the crystal is queued for saving when it changes. |
| Obsolete files | A file replaced by a save is deleted only after the metadata or journal records that no longer refer to it have been saved. |
| Unreadable data | A file or object that exists but cannot be read, such as a locked file, is reported as a failure that can be retried. It is not replaced with default data. |
| Damaged data | Damaged storage metadata is restored from the previous snapshot and the journal. Damaged or lost auxiliary files are restored from the backup, or from their histories and the journal. |
| Backups | Data loaded from a backup, including journal files, is also restored to the primary location. `CrystalOptions.GlobalStorage` uses the default backup directory. |
| Histories | Existing data is taken over when `NumberOfHistoryFiles` is changed to or from zero. |
| Releases | A suspended or failed release no longer leaves a collection closed to new writers. |
| Background saves | The journal task continues after an exception. Failed automatic saves are retried after `SaveDelay`, and failed releases once per second. Committed changes of `RepeatableRead` collections, and metadata without a journal, are saved after `SaveDelay`. |
| Shutdown | The clean-shutdown marker is omitted while changes exist only in the journal. Locked data is retried at short intervals first. |
| Storage preparation | A storage that could not be prepared is prepared again at the next access. |
| Diagnostics | `TestAllJournals` no longer affects live data, auxiliary files, or the journal. |

Version 0.51.0 with Tinyhand 0.148.1 could not start after a crash if the same member of a storage point had been changed twice since its last save: the replayed changes were recorded again, so the replay never ended and the journal grew until the disk was full. The updated Tinyhand no longer records replayed members. Independently of it, the replay range is now fixed in advance, and nothing is recorded during a replay.

## API changes

- Removed the unused `CrystalFiler.Delete(Waypoint)` and `CrystalFiler.DeleteAfter(ulong)`, and `CrystalData.Filer.ReadOnlyMemoryStream`, which is replaced with `System.IO.ReadOnlyMemoryStream` of .NET 11.
- Added `IFiler.TryListAsync`, which reports a failure instead of returning an incomplete list.

## Allocation and speed

Internal storage and filer operations use pooled asynchronous state, and the normalized path of a file operation is created once. The following values compare 0.51.0 with this version. Both ran on .NET 11 with 2,000 storage points, a journal, and local files; each value is the best of six runs.

| Operation | Time | Allocation |
| --- | ---: | ---: |
| Change a journaled member | 47 → 53 ns | 0 → 0 B |
| Lock a loaded storage point and change it | 127 → 134 ns | 8 → 8 B |
| Get a loaded storage point | 21 → 21 ns | 0 → 0 B |
| Save a new storage point | 307 → 305 µs | 2,985 → 1,814 B |
| Save a changed storage point | 277 → 299 µs | 3,897 → 2,409 B |
| Load a storage point | 58 → 54 µs | 2,979 → 2,042 B |

A change takes a few nanoseconds longer, because a memory barrier ensures that a change made during a save is not missed. Saves and loads are dominated by the file system, and their times vary by about 10% between runs.

## Regression coverage

New tests restart the control on the same files after a simulated crash, and cover recovery of crystals and storage points, unreadable and damaged files, backups, histories, failed saves and releases, background tasks, dynamic crystals, S3 operations with an in-process server, console queries, and the local filer. `RandomRecoveryTest` compares the data restored after random operations with the expected data.

## Verification results

- Release solution build: **0 warnings, 0 errors**.
- Full test suite: **307 passed, 0 failed, 0 skipped** on both Windows x64 and Linux x64. The baseline had 114 passing tests.
- `RandomRecoveryTest` with 20 seeds per case passed on both systems.
- Windows x64 NativeAOT publish succeeded without warnings. Running QuickStart twice printed `Id: 0 → 1` and `Id: 1 → 2`.

Coverage was collected from the Release build with `dotnet-coverage`. Package rates include Tinyhand/ValueLink generated code. The hand-written line metric unions hits by source file and line number, excluding `obj` paths.

| Metric | Before | After |
| --- | ---: | ---: |
| CrystalData package line coverage | 60.85% | 81.63% |
| CrystalData package branch coverage | 52.61% | 73.40% |
| Hand-written line coverage | 74.18% (3,717 / 5,011) | 93.53% (5,206 / 5,566) |

Selected hand-written file coverage:

| File | Before | After |
| --- | ---: | ---: |
| `CrystalControl.cs` | 72.37% | 95.83% |
| `CrystalObject.cs` | 80.37% | 94.03% |
| `StorageControl.cs` | 78.59% | 97.61% |
| `StorageMap.cs` | 78.33% | 91.51% |
| `StorageObject.cs` | 85.75% | 91.70% |
| `StoragePoint.cs` | 78.49% | 96.43% |
| `CrystalFiler.cs` | 74.32% | 93.02% |
| `LocalFiler.cs` | 76.62% | 92.02% |
| `S3Filer.cs` | 0.00% | 85.06% |
| `SimpleJournal.cs` | 88.44% | 95.60% |
| `SimpleStorage.cs` | 73.77% | 94.66% |
| `RsCoder.cs` | 67.74% | 89.52% |
| `CrystalDataQueryDefault.cs` | 2.33% | 94.87% |

Coverage gaps remain in guards against use before preparation, cancellation, the hardware-specific paths of `RsCoder`, and guards against malformed journals. These measurements describe exercised code, not proof that all races or corruption scenarios are excluded.

## Later changes

The sections above describe version 0.52.0. Later versions changed the following behavior:

| Version | Change |
| --- | --- |
| 0.54.0 | The capacity of the journal is enforced. A file is deleted only after all changes in it have been saved in snapshots and storage files. Changes in the journal are also kept if the application saves its data after a failed start. |
| 0.55.0 | A journal file that is required, but cannot be read, is reported as a failure that can be retried, like a snapshot. The data is not accessible and not saved until the file has been read. A damaged journal file affects only the data that depends on it. |
| 0.55.0 | Automatic saves no longer wait for locked storage points. A cancellation ends the wait of `Store` for a locked storage point, and the metadata of the data that has already been saved is still written. |
| 0.55.0 | Storage files that a crash has left without a record in the metadata are deleted after the next start. They are kept if metadata, journal files, or storage files have been lost, or if they were written shortly before the start. |
| 0.55.0 | Removed API without effect: `CrystalSource`, `CrystalSourceAndResult`, `YesOrNoOrYesToAll`, `StoragePointState`, `AddStorageResult.DuplicatePath` and `NoStorageKey`, `StorageId.Extension` and `Empty`, `CrystalOptions.SaveInterval`, `StorageControl.SaveInterval`, `ICrystalDataQuery.NoSupplementFile` and `InconsistentJournal`, and the parameter of `StoragePoint.AddToSaveQueue`. |
| 0.56.0 | Data that is moved from its parent to a storage is recorded in the journal or written to a file at once, and the previous version of the parent is kept until then. Data is moved if a storage is added to the configuration of a crystal, or if a type becomes structural. Before, a crash during or shortly after the move could lose the data. If there were more crystals than `MaxConcurrentUnloads`, a normal shutdown could also lose data that was still stored in a crystal. |

If a crash also loses the latest records of the journal, a file can remain that is listed in the index of the storage, but does not belong to a storage point. Such files are not deleted, because applications can add files to the index with `IStorage`.

## Reproduction

```shell
dotnet build CrystalData.slnx -c Release
dotnet test CrystalData.slnx -c Release --no-build --no-restore
dotnet tool install dotnet-coverage --tool-path artifacts/tools
artifacts/tools/dotnet-coverage collect "dotnet test CrystalData.slnx -c Release --no-build --no-restore" -f cobertura -o artifacts/coverage.cobertura.xml
```

Set the environment variable `CRYSTALDATA_RANDOM_SEEDS` to the number of random patterns per case; the default is 3.

## Verification limits

- S3 operations were tested with an in-process server that emulates the requests in use, not with a live bucket, credentials, or network failures.
- Crashes were simulated by restoring the files at the time of the crash. Power loss and partially written sectors were not tested.
- Snapshot writes without histories still overwrite in place. Persistence is not an atomic transaction across crystals, journals, storage files, and backups.
- A record larger than 16 KB is not journaled, so the change can be recovered only after the next save. `SimpleJournalConfiguration.JournalCapacityInMBs` was not enforced before version 0.54.0.
- Custom journal records (`ITinyhandCustomJournal`) of the object referenced by a storage point are not replayed, since `JournalRecordType.AddCustom` identifies its storage files there. Members of the object can use them.
- Tinyhand 0.151.0 changed the type identifiers of closed generic types. They are updated when the storage points are attached to a crystal, but data of such types that exists only in the journal of a crashed session with an earlier version cannot be restored.
- Application mutations of root objects, referenced collection values, and singleton observers require application-level synchronization. Cross-process writers and controls sharing writable paths remain unsupported.

## Previous review (2026-10-06)

Reviewed on 2026-10-06 with .NET SDK 10.0.401 on Windows x64.

### Scope

The review covered crystal lifecycle and configuration, local/S3 filers, journal recovery, storage points and their metadata, serialization helpers, sample applications, XML documentation, and the README. Existing commented-out code was preserved.

### Corrections

| Area | Corrected behavior |
| --- | --- |
| Crystal lifecycle | Concurrent initial loads share one deserialization. Saves wait for loading; failed lazy loads report an error. Reconfiguring a loaded crystal writes its unchanged data to the new destination. Volatile crystals do not write an initial snapshot. |
| Recovery snapshots | A failed recovery write preserves the original snapshot, and cleanup errors are returned for retry. |
| Shutdown metadata | Startup validates and awaits removal of the clean-shutdown marker and reports metadata preparation failures. |
| Filer queues | Operations on the same canonical local path execute in submission order. Waiting behind another operation counts toward the timeout. Flush includes queued operations. |
| Memory ownership | Completed jobs return to the pool. Timed-out reads and aborted writes release pooled buffers after completion. Cloned single filers retain their timeout. |
| Journals | Reads include buffered records and respect the requested byte range. Recovery rejects truncated records and missing/non-progressing chunks. Interrupted-merge leftovers are reconciled only after checking the replacement's length and hash. |
| Storage points | Read-only acquisition does not create missing data. Deleted points cannot be resurrected through acquisition. Unloaded parents reconnect children before deletion. In-place deserialization discards stale cached point references. Closed generic formatters are registered for structural journal replay without reflection. |
| Storage accounting | Published maps are fully initialized; duplicate maps are not registered twice. Usage is derived from the backing storage. Pin/unpin transitions preserve accounting. Metadata rejects invalid entries and replay updates usage idempotently. |
| Utilities | `MonoData` uses a stable synchronization lock across in-place restoration, validates collection invariants, and avoids allocating entries at zero capacity. Disposed memory streams reject reads. |
| S3 | Reads fill a pooled buffer directly and validate the response length. Missing objects are distinguished from other failures. Bulk deletion checks per-object errors. |
| Samples and docs | Advanced examples check initialization/save results and isolate helper metadata. README and XML comments describe actual lifecycle, ownership, scheduling, and recovery behavior. |

### Allocation reductions

- Reuse completed filer jobs instead of abandoning their pool entries.
- Read S3 responses directly into one rented buffer, removing the `MemoryStream` and `ToArray` copies.
- Parse waypoint, storage ID, and journal book names into stack buffers.
- Avoid temporary task/result arrays for paired storage operations, completed `ValueTask` conversions, journal read lists when data is already resident, and intermediate path substrings.
- Bound save workers to available work and construct crystal snapshots without LINQ iterator/builder allocations.
- Remove unused internal `HashHelper`, `MonoTemplate`, and crystal-plane enumeration code.

These are verified code-path and ownership changes; no end-to-end throughput improvement is claimed without a representative workload benchmark.

### Regression coverage

New tests cover concurrent load/save coordination, destination changes without data changes, volatile initialization, failed lazy loading, metadata retries, marker validation, failed recovery writes, queued timeouts, FIFO flush, path aliases, buffer ownership, pooled-job reuse, exact journal ranges, interrupted merges, storage deletion/replay/accounting, collection restore contention, and malformed serialized metadata.

### Verification results

- Release solution build: **0 warnings, 0 errors**.
- Full test suite: **114 passed, 0 failed, 0 skipped**, including **47 added cases**. The baseline had 67 passing cases.
- Forty lifecycle, queue, storage-integrity, and utility tests passed in three additional runs to check scheduling-sensitive behavior.
- Windows x64 NativeAOT publish succeeded. Running the resulting QuickStart executable twice verified `Id: 0 → 1` on the first run and `Id: 1 → 2` on the second.

Coverage was collected from the Release test executable with `dotnet-coverage`. Package rates include Tinyhand/ValueLink generated code. The hand-written line metric unions hits by source file and line number, excluding `obj` paths so closed generic instantiations are not counted repeatedly.

| Metric | Before | After |
| --- | ---: | ---: |
| CrystalData package line coverage | 58.33% | 60.87% |
| CrystalData package branch coverage | 50.48% | 52.63% |
| Hand-written line coverage | 71.34% (3,445 / 4,829) | 74.16% (3,716 / 5,011) |

Selected hand-written file coverage:

| File | Before | After |
| --- | ---: | ---: |
| `CrystalObject.cs` | 77.07% | 80.37% |
| `FilerBase.cs` | 84.29% | 87.83% |
| `SimpleJournal.cs` | 86.57% | 88.44% |
| `StorageObject.cs` | 85.32% | 85.75% |
| `SimpleStorageData.cs` | 75.51% | 79.17% |
| `MonoData.cs` | 86.46% | 87.62% |
| `S3Filer.cs` | 0.00% | 0.00% |

Coverage gaps remain in live S3 operations, interactive recovery choices, and less common failure paths. These measurements describe exercised code, not proof that all races or corruption scenarios are excluded.

Local verification outputs are under ignored `artifacts/`: `review-build.log`, `review-final-test.log`, `review-baseline.cobertura.xml`, `review-final.cobertura.xml`, `review-contention-*.log`, and `review-nativeaot-*.log`.

### Environment

The Windows sandbox initially denied directory moves in its redirected temporary directory. Pointing `TEMP` and `TMP` at `artifacts/test-temp` allowed the same tests to run without changing their assertions. Building with `-m:1 -p:UseSharedCompilation=false` and `MSBuildEnableWorkloadResolver=false` avoided sandbox-specific MSBuild/workload service issues.

NativeAOT publishing required running MSBuild outside the sandbox because its isolated task host was blocked. It then completed successfully using the cached dependencies.

### Verification limits

- S3 code was compiled against the configured SDK; live bucket/credential/network integration was not exercised.
- Synthetic interrupted-merge and write-failure tests do not simulate every process crash, filesystem failure, or power-loss condition.
- Snapshot writes without histories still overwrite in place. Persistence is not an atomic transaction across crystals, journals, storage files, and backups.
- Journal replay is not transactional; malformed records can be logged after earlier records have changed memory. A successful startup does not certify complete replay.
- Application mutations of root objects, referenced collection values, and singleton observers require application-level synchronization. Cross-process writers and controls sharing writable paths remain unsupported.
