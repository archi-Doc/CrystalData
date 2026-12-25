# Persistence review

This report describes how CrystalData keeps saved data safe, what was corrected in version 0.57.0, and which limits remain (state: 2026-12-25). In the tables, "new version" means 0.57.0. The [README](https://github.com/archi-Doc/CrystalData/blob/main/README.md#saving-and-shutdown) describes the behavior for users of the library.

- [Guarantees](#guarantees)
- [Corrections since 0.56.0](#corrections-since-0560)
- [Changed behavior and API](#changed-behavior-and-api)
- [Journal records and compatibility](#journal-records-and-compatibility)
- [Tests](#tests)
- [Remaining limits](#remaining-limits)
- [Earlier versions](#earlier-versions)

## Guarantees

| Guarantee | How it is achieved |
| --- | --- |
| **A save does not damage the previous data.** | Snapshots (with `NumberOfHistoryFiles` of at least 1) and storage files are always new files, whose content is checked by a hash. The replaced file is deleted after the new one can be found: a snapshot after the next one has been written, a storage file after its successor has been recorded in the saved journal or metadata. |
| **After a crash, all journaled changes are restored**, except those of about the last second. | Each change is recorded with its position in the journal. A snapshot and a storage file contain the position from which the records are applied to them. |
| **Restored data is a state that existed.** | If a change is missing in the journal, later changes of the same data are not applied to an older version. A missing change is found by its position, by a gap between the files, or by a [mark](#journal-records-and-compatibility). The journal records each property, so only the first changes of the last lock can be restored. |
| **Data that exists but cannot be read is not replaced.** | "Does not exist", "is damaged", and "cannot be read at present" are different results. In the last case, `PrepareAndLoad` or the access fails, and can be repeated. This also applies to the supplement file, the journal, and directories that disappear. |
| **One failure does not affect other data.** | A failed save, a locked storage point, or an unavailable backup does not prevent other data from being saved. The failure is reported at the end, and the save is repeated. |
| **A committed change is not lost during a release.** | Data is saved before its `RepeatableRead` collections are closed, and is only removed from memory if it has not changed since it was serialized, except after `TimeoutUntilForcedRelease`. |
| **Files are deleted only if they are not needed.** | Journal files are deleted after all changes in them have been saved. The files that a restored older version depends on are kept, too. Storage files that a crash has left are only deleted if no metadata, journal file, or storage file is missing. |
| **Data that is moved to a storage always has a valid copy.** | The parent refers to the new storage point only after its file has been written, or its data has been recorded in the journal. |
| **A clean shutdown is only reported if everything was saved.** | The mark is omitted if changes exist only in the journal, or if a crystal could not be loaded after a crash. The next start then applies the journal. |

## Corrections since 0.56.0

The defects were found by reading the code, by randomized tests with injected failures, and by terminating real processes. Each correction of the behavior has a regression test, except for a few details that only the randomized tests cover. Defects that only existed between two development steps are not listed.

### Data loss

| Situation | Before |
| --- | --- |
| Data with more than 64 MiB, 2,097,152 elements in a collection, or 256 nested levels | It was saved, but could not be loaded. |
| A journal file was missing | The changes in the files before it were lost, too. |
| A damaged journal file that was no longer needed | After the next crash, all changes of that session were lost. |
| The journal had reached its capacity, and the process ended during the first save of a session, or the latest snapshot or storage file of data that had not changed for a long time was lost | Changes that the journal contained were not restored. |
| One of two journal directories failed | New changes were not written to the other one. |
| A crash while data was being moved to a storage that could not be written | The moved data was lost. |
| A storage file was missing or incomplete after a crash, and the journal restored its data | The restored data was not saved again, not even by `Store`. It was lost at the next start, or replaced with an older version. |
| The latest storage file was lost, and the process crashed later | The valid older file, or the journal files that it depended on, could have been deleted. If there was no older file, new changes could not be restored. |
| The process ended while a snapshot was being written to the backup | The incomplete backup was not written again until the data changed. If the main files were lost, older data was loaded. |
| Another program locked the latest snapshot or storage metadata at the start | Older data was used, and replaced the latest data. |
| Another program locked the supplement file at the start | It was treated as missing, so that `RequiredForLoading` had no effect. |
| A new storage point was used while the object that contains it was being released, or a storage point in its data while another thread loaded this data | The change was lost, or existing data was replaced with new data. |
| Two threads used a storage point for the first time at the same moment, while its data was being moved to a storage | The data could be missing in the list of the data in memory, so that `Store` and `StoreAndRip` did not save its changes. |
| A storage point was being loaded when `StoreAndRip` started | It could be locked and changed after everything had been saved, so that the change was lost. |
| Data was changed while `StoreAndRelease` removed it, or a crystal was also registered as a singleton | The change was lost. |
| The system clock was set forward while `StoreAndRelease` or `StoreAndRip` waited for a writer of a collection | The collection was released before `TimeoutUntilForcedRelease`, so that the writer could not commit. |
| A crystal that is created at run time could not be loaded before a clean shutdown, or its snapshot was newer than the saved journal | Its changes were lost. The same applied to crystals with `isUnmanaged: true`. |
| A crystal that is created at run time was deleted, and then configured again | `Store` and `StoreAndRip` did not save it. |
| `StoreAndRip` failed with a timeout while it wrote the mark of a clean shutdown | The mark could appear later, so the next start ignored the journal. |
| One object could not be saved | Other objects, and the journal, were not saved in the same call. |
| Two crystals used the same storage directory, but its path was written differently | The metadata of one storage replaced that of the other one, so that the storage points of one crystal had no data at the next start. |
| `crystal.Delete()` with a storage in `DataDirectory` | All files in `DataDirectory` were deleted. |
| `crystal.Delete()` with a storage that other crystals use | Data that they saved later was not found after a crash. |
| The first save after `NumberOfHistoryFiles` had been changed to or from 0 was interrupted | The data of the previous setting was not loaded. |
| `NumberOfHistoryFiles` was changed to 0 after a crash | The changes in the journal were not restored. |
| `Set`, `DeleteData`, or a factory changed a storage point without a storage | The change was saved with the next change of the crystal, or after `SaveInterval`. |
| A journal in `DataDirectory` itself, or data in the root of an S3 bucket | It was not found at the next start. |

### Wrong data

| Situation | Before |
| --- | --- |
| A change of more than 16 KB, followed by a crash before the next save | Later changes were applied to data without the large change. |
| A crash lost records that a snapshot already contained, and this snapshot was damaged later | The older snapshot was combined with later changes. |
| The rebuild of an older snapshot failed halfway | Records were applied twice, which is wrong for custom records such as counters. Custom records of a crystal's own object were skipped. |
| Changes that a clean shutdown had given up | They returned after a later crash, or after the loss of a later file, mixed with new changes. |
| The latest storage file was lost, and the process ended before the restored data had been saved | Later changes were applied to the older file, without the changes in between. |
| The supplement file and the first journal file were lost | Later changes were applied to older data. |
| A save failed in one location, or reported a failure although the file existed | Its snapshot could be loaded instead of a later one. |
| `SaveFormat` was changed to `Utf8` | A binary snapshot could be read as text, with wrong values. |
| Loading into a singleton failed, or a crystal was deleted | Members kept old values. |
| `MonoData` was cloned | The copy was empty. |
| The data of a storage point without a storage could not be serialized | The crystal was saved with incomplete data. |
| A snapshot was taken while a generated property was being set | The change could be missing, although the snapshot was regarded as newer. Tinyhand 0.153.0 assigns the value before it adds the record. |

### Failed start

- With `useQuery: true`, the next start after `crystal.Delete()` asked about the deleted files. `LoadAllCrystals` failed as soon as a crystal had been deleted.
- After the journal had lost its latest records, intact data was reported as lost.
- A corrected or replaced access key of S3 was only used after a restart. A storage file in S3 that was too short caused an exception at each access, instead of the use of the previous version.
- The log did not contain which directory or bucket could not be used, and why, or which snapshots were damaged.

### Blocked application

- After a failed or canceled release, `RepeatableRead` collections could stay closed for writers. `StoreAndRelease` and `StoreAndRip` waited forever for a writer of a collection in a storage point.
- `StoreAndRelease` and `StoreAndRip` did not end while other threads loaded storage points. They and `Store` also waited as long as file operations were added.
- Objects that could not be released delayed the saves of others. Many failing crystals with `SaveDelay = 0` were saved again in a loop without a pause.
- The journal waited for the files of moved data, and for a backup that did not respond.
- `DeleteData(forceDeleteAfter)` waited for the scope of the storage point itself. A save that was called through `IStructuralObject` could block a synchronization context.
- `crystal.Delete()` failed if a file in the storage was being written at the same time.

### Leaked files

- While one location failed, each attempt left another snapshot in the other one.
- Files of the previous `NumberOfHistoryFiles` setting stayed if their deletion failed once.
- The journal was not limited after a file had been damaged, or a crystal had been deleted.
- Unlisted storage files were never deleted again if a process had ended while the metadata of the storage was being written, or in the first second of a new storage. They also stayed because of data that was still being moved, or if they were only in the backup.
- Storage points and files that were saved, added, or deleted less than about a second before a crash could stay in the metadata, although nothing referred to them. The same applied to a new storage point that was deleted while another thread used it.
- Empty journal files, which a crash can leave, were not deleted. On Linux, a terminated process can also leave a part of the last journal file. It was regarded as damaged, so unlisted storage files were never deleted again. It is now deleted: its records were never reported as saved.
- Crystals without a file were written to `DefaultBackupDirectory`. Existing files of this kind are not deleted.

### Performance

- Access to storage points in memory takes no global lock, so that it scales with the number of threads.
- Storage points are saved by four tasks at the same time. A background save of a crystal does not serialize its unchanged storage points.
- File operations, snapshots, and journal records allocate less. An unchanged supplement file is not written again.
- The journal is read in parts of at most 16 MB, and a merged file is not written again by each merge.
- `RsCoder` decodes long shards in blocks, and `MonoData` replaces a value without an allocation.

Median of 8 alternating runs of both versions (`Benchmark -- quick`) on the same computer:

| Operation | 0.56.0 | New version |
| --- | ---: | ---: |
| Change a journaled property | 48 ns, 0 B | 33 ns, 0 B |
| Get the data of a storage point in memory | 21.7 ns, 0 B | 4.0 ns, 0 B |
| Lock a storage point in memory and change it | 124 ns, 0 B | 80 ns, 0 B |
| Load a storage point from its file | 66 µs, 1,906 B | 68 µs, 1,386 B |
| Save a changed storage point | 246 µs, 1,419 B | 246 µs, 962 B |
| Save a new storage point | 252 µs, 1,850 B | 253 µs, 1,402 B |
| Save a small crystal after a change | 380 µs, 3,723 B | 383 µs, 1,950 B |
| `Store` after changing 100 of 2,000 storage points | 29.5 ms, 317 KB | 12.6 ms, 229 KB |
| Record 1,000 changes, and save the journal | 355 µs, 2,937 B | 360 µs, 2,520 B |

Saving a crystal after a storage point in it was added or deleted takes about 45 % longer than with 0.56.0 (0.94 ms instead of 0.65 ms), because the journal is saved before it.

## Changed behavior and API

| Area | Change |
| --- | --- |
| Start | `PrepareAndLoad` returns a failure if the latest snapshot, the storage metadata, or the supplement file exists but cannot be read, unless the backup or the journal contains the latest data. |
| Automatic saves | Data with a change of more than 16 KB is saved within about a second. A crystal that is changed in this way all the time is written about once per second. |
| Automatic saves | Changes of storage points that are not detected are saved once per `SaveInterval`, not with each automatic save of the crystal. `crystal.AddToSaveQueue()` does not include them: use `point.AddToSaveQueue()`. |
| Automatic saves | A storage point that was restored from an older file is saved within about a second. Until then, the journal can exceed its capacity. |
| Storage points | A storage point that is used for the first time after the object that contains it has been released returns `Obsolete`. Before, its data was lost. The same applies to storage points of a deleted crystal. |
| All saves | The journal is saved before a crystal with a storage if storage points have been added or deleted, and before the metadata of the storage also if files have been added. A save can therefore write an additional small journal file. It does not wait longer than `FilerTimeout` for a journal that does not respond. |
| Storage points | `DeleteData` throws an `IOException` if the file cannot be read, and can be called again. `forceDeleteAfter` also ignores the scope of the storage point itself. |
| Releases | `TimeoutUntilForcedRelease` also applies to collections in storage points. A crystal that is registered as a singleton is saved, but stays in memory. |
| Releases | `StoreAndRelease` and `StoreAndRip` do not wait for storage points that other threads load in the meantime. This data stays in memory. |
| Shutdown | A storage point that is being loaded when `StoreAndRip` starts returns `Shutdown`. |
| Deletion | `crystal.Delete()` deletes only the files of the storage if its directory contains `DataDirectory`. `crystal.Data` is then a new object. |
| Deletion | A deleted crystal that was created at run time can be used again after `Configure`, as registered crystals already could. |
| Recovery | After a crash, the latest snapshots in the backup are also read, and incomplete ones are written again. The background task also lists the files in the backup of a storage. |
| Recovery | If the journal rebuilds the data of a storage point, the start checks that each recorded file exists: about 0.1 ms for each recorded save, or one request to S3. |
| Log | A damaged snapshot that would have been loaded is logged as an error with its path. A change of more than 16 KB is logged as a warning instead of an error, because it is no longer lost. |
| Backups | Crystals without a file are not written to `DefaultBackupDirectory`. A new backup location receives unchanged crystals, too. |
| Memory | New default data counts 256 bytes until its first save. The release order is an approximation of "least recently used". |
| S3 | A read beyond the end of an object returns `CorruptedData` instead of `FileOperationError`, as for local files. |
| `IJournal.Add` | Returns 0 for a record that is too large, instead of the current position. |
| `IJournal.ReadJournalAsync` | Returns at most 16 MB for each call, or one longer file. |
| `IFiler.FlushAsync` | Waits only for the operations that were queued before the call. `FlushAsync(true)` aborts the later ones. |
| `SerializeHelper.TrySerializeAndWrite` | Writes a temporary file, which then replaces the target. It returns `false` while the target is open. |

Removed or changed public API, from a comparison of the assemblies:

| API | Replacement |
| --- | --- |
| `CrystalMemoryResult` | None. No method returned it. |
| `CrystalExtensions.TryGetJournalWriter` | `IStructuralObject.TryGetJournalWriter(out root, out writer, includeCurrent)` |
| `CrystalUnit(UnitContext)` | `CrystalUnit()`. The DI container creates the object. |
| `FilerBase.Add(FilerWork)` returned a `Task` | It returns `void`. The task had always been completed. |
| `StorageMap` as a service of the DI container | `crystal.Storage.StorageMap` |

`S3Filer.GetQueuePath` (protected) was added.

## Journal records and compatibility

The formats of snapshots, storage files, storage metadata, and the supplement file have not changed. The journal can contain new records. All of them follow the locators of a crystal or a storage point:

| Record | Meaning |
| --- | --- |
| The byte 255 and a signature of 4 bytes (a *mark*, see `JournalGap`) | A change is missing here: it was too large, or was lost by a crash after a snapshot had been saved. |
| A mark with a position | The changes since this mark were discarded after a crash. New changes follow. |
| A mark with position 0 | The snapshots were deleted, so that no earlier record is needed. |
| The location of a storage file, followed by `true` | The file of moved data is being written. The record is added again without this value when it has been written. |
| The location of an older storage file, or an empty location | The later files were lost, or all files were lost. |
| `AddCustom` with the identifier of a storage point, below a storage point of the parent | The data that was stored in the parent has been moved to this storage point. |

| Direction | Result |
| --- | --- |
| 0.56.0 to the new version | All files are read, also after a crash. 0.56.0 does not mark a change that is too large for the journal, so the later changes in its journal are applied without it. |
| New version to 0.56.0, after a clean shutdown | All files are read. |
| New version to 0.56.0, after a crash | 0.56.0 ignores the marks, logs "data recovery was unsuccessful", and applies the later changes. It does not understand the records of moved data. Shut down cleanly before you return to 0.56.0. |

If the journal is in `DataDirectory` itself (an empty path) or in the root of an S3 bucket, shut down cleanly and delete the journal files before you update. Version 0.56.0 did not find these files at the start, so they can contain overlapping positions.

## Tests

The suite has 1,122 tests (464 in version 0.56.0). It takes about 40 seconds.

| Test | Purpose |
| --- | --- |
| Regression tests | One or more for each correction. They restart the control on the same files after a simulated crash, a failed write, a locked file, or a lost file. |
| `ModelRecoveryTest` | Executes random operations, failures, and crashes, and compares the restored data with a model that knows which states are allowed. |
| `RandomRecoveryTest`, `LargeChangeTest` | Random changes with crashes, and changes that are too large for the journal. |
| `ReleaseStressTest`, `MovedDataStressTest` | Commits during continuous releases, and data that is used, saved, and released while it is moved to a storage and some writes fail. |
| `KilledProcessTest` | States that were found by terminating real processes, such as empty files, incomplete backups, and files that nothing refers to. |
| `SnapshotRestoreTest`, `StorageFallbackTest`, `JournalCapacityRecoveryTest` | Which version and which records are used after the loss of snapshots, storage files, and journal files. |
| `InterruptedSaveTest`, `InterruptedCleanupTest`, `JournalLimiterTest` | Canceled and failed saves and releases, and the conditions for the deletion of storage files and journal files. |
| `DocumentedBehaviorTest` | Statements of the README and the XML comments that no other test covers. |
| S3 tests | Use a server in the same process that emulates the requests in use. |

- **Terminated processes**: `CrashTest` changes data with several threads in a process, and terminates it at random times, also during the recovery and `StoreAndRip` (see the [README](https://github.com/archi-Doc/CrystalData/blob/main/README.md#crash-test)). This was done more than 25,000 times on Windows and Linux. With the corrected library and 14 configurations, 3,819 terminations on Windows and 8,815 on Linux violated no guarantee. The largest loss of journaled changes was 0.95 s, or 1.45 s with changes of more than 16 KB. The median time of `PrepareAndLoad` in the next process was 100 to 150 ms.
- **Random patterns**: `ModelRecoveryTest` found eight defects. More than 50,000 patterns were executed, the last 16,800 without a failure.
- **Inserted defects**: about 465 of 529 small changes of the library were found by the tests. The others have no effect, are detected by a second check, or need a rare order of threads.
- **Compatibility**: a console program was built with 0.56.0 and with the new version. In 540 comparisons in both directions, after clean shutdowns and terminated processes, the data was equal, except for the large changes described above.
- All C# samples of the README and the XML comments were compiled, and the printed results of the README were checked. The web sample and the S3 sample were only compiled.

The tests execute 97.3 % of the hand-written lines of the library (7,479 of 7,684; 94.1 % in version 0.56.0). The other lines are mostly the code of `RsCoder` for processors without AVX2, default members of interfaces, and guards against impossible states and rare orders of threads.

To repeat the tests:

```shell
dotnet build CrystalData.slnx -c Release
dotnet test CrystalData.slnx -c Release --no-build --no-restore
dotnet tool install dotnet-coverage --tool-path artifacts/tools
artifacts/tools/dotnet-coverage collect "dotnet test CrystalData.slnx -c Release --no-build --no-restore" -f cobertura -o artifacts/coverage.cobertura.xml
```

| Environment variable | Effect |
| --- | --- |
| `CRYSTALDATA_RANDOM_SEEDS` | The number of random patterns for each case (default: 2 or 3) |
| `CRYSTALDATA_RANDOM_OFFSET` | The number of the first pattern |
| `CRYSTALDATA_RANDOM_SKIP` | The steps to skip. `python xUnitTest/reduce.py <seed>` finds them, to reduce a failure of `ModelRecoveryTest`. |
| `CRYSTALDATA_STRESS_MILLISECONDS` | The duration of each case of `ReleaseStressTest` and `MovedDataStressTest` (default: 700 and 400) |

## Remaining limits

**Data can be lost**

- With one version per storage point (the default), a damaged journal file can contain the only location of its new file. The storage point then has no data. Two versions avoid this.
- A clean shutdown gives up the journaled changes of crystals that are created at run time and have not been loaded since a crash. In a storage that only they use, a storage point can lose its data.
- The loss of the latest journal files is not detected, because it looks like a crash before they were written. If data has been moved from a crystal to a storage shortly before, the storage point then has no data. If the latest snapshot is missing, too, the older one is used without an error.
- If the latest metadata of a storage is damaged, and journal files have been deleted because of their size since the previous metadata, the storage points that were saved in the meantime use an older file, or have no data. The files stay in the storage. A backup avoids this. To avoid it without a backup, the journal would have to be kept for the previous metadata, too, so it would become larger.
- After `Configure` or `ConfigureFile`, the new file does not exist until the next save. If the process ends before, the data is only in the old file, and the journal does not restore the later changes.
- After a failed `PrepareAndLoad(useQuery: true)`, an access to `crystal.Data` does not use the query. If there is no valid file, it creates and saves new data.
- A change of a crystal that is in progress while `StoreAndRelease` removes the data can be lost.
- A write that has been completed can still be in the cache of the operating system during a power failure.

**Data can be mixed or older**, usually only after several losses

- Later changes can be applied to older data after several damaged files in two sessions, or if the supplement file is lost together with a snapshot or a journal file.
- If the latest snapshot and an earlier journal file are lost after a clean shutdown, the older snapshot is used without the changes before the lost journal file. After a crash, these changes are applied.
- If `NumberOfHistoryFiles` is changed to or from 0 and back before the next save, the older file can be loaded. The two kinds of files have no common order.
- `crystal.StoreData()` writes nothing if the data has returned to the last saved state. After a crash within the next second, the change in between is restored.
- There are no transactions across crystals, storage files, the journal, and backups.

**Operation**

- A `RepeatableRead` collection that is a member of the data rejects new writers while a release waits for its current writer. ValueLink has no way to open it again.
- If an object with more than 16 KB of data that has not been moved to the storage yet is added to a collection or assigned to a property, and the storage cannot be written, the journal is not saved until the data has been written.
- If a storage does not respond, `StoreAndRip` waits up to `FilerTimeout` for each storage point. A cancellation token limits this.
- While a backup location fails, storage points are not saved, and stay in memory. Their changes are in the journal.
- After a crash, the errors "The journal file was read, but data recovery was unsuccessful" and "Journal files ... have been lost" are sometimes logged although nothing has been lost: if a snapshot already contains the deletion of an item in the journal, or if the first start of an application was interrupted.
- A damaged journal file is read from the backup each time, but is not repaired. A damaged file in the backup of the journal is not deleted if the main file has been lost, too.
- After a crash, storage points and files that nothing refers to can stay in the storage: if they were saved or deleted shortly before, and there is no journal; if they were added less than about a second after a change of more than 16 KB in the object that contains them; or if their data was moved from a crystal while it was being saved.
- `StoreAndRelease` can throw an `IOException` if a crystal with a storage is being deleted at the same time.
- A journaled change that is nested deeper than 256 levels is not restored, and neither are custom records (`ITinyhandCustomJournal`) of the object that a storage point refers to. Members of this object can use them.
- `TestAllJournals` can report differences for unordered collections, because it compares bytes.

**Not verified**

- S3 with a live bucket, power failures, and partially written sectors.
- macOS. The tests ran on Windows x64 and Linux x64 (Ubuntu in WSL).
- Terminated processes with `NumberOfHistoryFiles = 0`, and with NativeAOT.

## Earlier versions

The reports about these versions are in the history of this file.

| Version | Correction |
| --- | --- |
| 0.52.0 | Replay after a crash without repeated records, recovery of storage points and backups, unreadable files are not replaced. `CrystalFiler.Delete(Waypoint)`, `CrystalFiler.DeleteAfter(ulong)`, and `ReadOnlyMemoryStream` were removed. Data of closed generic types that exists only in the journal of a crash with an earlier version cannot be restored, because their identifiers have changed. |
| 0.54.0 | The capacity of the journal is enforced. Changes in the journal are kept after a failed start. |
| 0.55.0 | Unreadable journal files are reported and can be read later. Automatic saves do not wait for locked storage points. Storage files left by a crash are deleted. API without effect was removed: `CrystalSource`, `CrystalSourceAndResult`, `YesOrNoOrYesToAll`, `StoragePointState`, `AddStorageResult.DuplicatePath` and `NoStorageKey`, `StorageId.Extension` and `Empty`, `CrystalOptions.SaveInterval`, `StorageControl.SaveInterval`, `ICrystalDataQuery.NoSupplementFile` and `InconsistentJournal`, and the parameter of `StoragePoint.AddToSaveQueue`. |
| 0.56.0 | The previous snapshot is kept until data that was moved to a storage has been saved. |
