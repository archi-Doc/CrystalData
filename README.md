# CrystalData

[![NuGet](https://img.shields.io/nuget/v/CrystalData)](https://www.nuget.org/packages/CrystalData) [![Build and Test](https://github.com/archi-Doc/CrystalData/actions/workflows/test.yml/badge.svg)](https://github.com/archi-Doc/CrystalData/actions/workflows/test.yml)

CrystalData saves C# objects to files. It loads them when the application starts, saves changes in the background, and restores the data after a crash. Your code works with ordinary objects in memory. There is no database server and no query language.

- **Safe files**: a save writes a new snapshot file with a hash. If a file is damaged or missing, an older snapshot or a backup is loaded instead, and an optional journal restores the latest changes.
- **Large data**: parts of the data can have their own files, which are loaded on demand and released when too much memory is used.
- **Local files and Amazon S3**: only the configuration is different.

CrystalData uses [Tinyhand](https://github.com/archi-Doc/Tinyhand) for serialization, [ValueLink](https://github.com/archi-Doc/ValueLink) for collections, and [Arc.Unit](https://github.com/archi-Doc/Arc.Unit) for dependency injection and logging. NativeAOT is supported.

This document and the API use the following terms:

| Term | Meaning |
| --- | --- |
| **Crystal** | One data object with its files and settings. `ICrystal<TData>` gives access to it. |
| **`CrystalControl`** | The service that loads, saves, and shuts down all crystals. |
| **Snapshot** | A file with the complete data of a crystal. The snapshots that are kept are called *history files*. |
| **Structural object** | An object of a type with `[TinyhandObject(Structural = true)]`. It reports its changes, so that they are saved soon and can be written to the journal. |
| **Journal** | Files that contain the changes made after the snapshots. |
| **Storage point** | `StoragePoint<TData>`: a member whose data has its own file and is loaded on demand. |
| **Storage** | The directory with the files of the storage points, and the metadata that lists them. |
| **Supplement file** | `CrystalData.Supplement`. It records which data was saved, and which part of the journal is no longer needed. |
| **Goshujin** | The owner of the objects of a ValueLink collection, generated as the nested class `GoshujinClass`. |
| **Rip** | The final shutdown. After it, the next start does not need the journal. |

## Contents

- [Requirements and installation](#requirements-and-installation)
- [Quick start](#quick-start): [How it works](#how-it-works), [Basic rules](#basic-rules)
- [Choosing a feature](#choosing-a-feature)
- [Defining data](#defining-data): [Classes](#classes), [Locks](#locks), [Collections](#collections)
- [Registering and accessing data](#registering-and-accessing-data)
- [Configuration](#configuration): [Crystals](#crystals), [Global options](#global-options), [Files and directories](#files-and-directories), [Backups](#backups)
- [Saving and shutdown](#saving-and-shutdown): [Automatic saves](#automatic-saves), [Manual saves](#manual-saves), [Shutdown](#shutdown)
- [Journal](#journal)
- [Storage points](#storage-points): [Reading and changing](#reading-and-changing), [Collections of storage points](#collections-of-storage-points), [Memory](#memory), [Deleting](#deleting)
- [Loading and recovery](#loading-and-recovery): [Lost changes](#lost-changes), [Deleted files](#deleted-files), [Queries](#queries)
- [Amazon S3](#amazon-s3)
- [Other features](#other-features)
- [Results and exceptions](#results-and-exceptions)
- [Cautions](#cautions): [Common mistakes](#common-mistakes), [Limits](#limits)
- [Other information](#other-information)

## Requirements and installation

- .NET 11 SDK or later, and a target framework of `net11.0` or later

```shell
dotnet add package CrystalData
```

The package also installs Tinyhand and ValueLink with their source generators, and Arc.Unit.

| Namespace | Contents |
| --- | --- |
| `CrystalData` | The builder, the configurations, `CrystalControl`, `ICrystal<TData>`, `StoragePoint<TData>`, and the utilities |
| `Tinyhand` | `[TinyhandObject]`, `[Key]` |
| `ValueLink` | `[ValueLinkObject]`, `[Link]`, `AcquisitionMode`, `DataScope<TData>` |
| `Arc.Unit` | The methods of the builder contexts, such as `context.AddSingleton<T>()`, and logging |
| `Arc.Threading` | `SemaphoreLock` |
| `CrystalData.UserInterface` | `ICrystalDataQuery` |
| `CrystalData.Filer` | Low-level file access |

The extension methods `GetRequiredData`, `IsSuccess`, and `IsFailure` need no `using` directive.

## Quick start

```csharp
using CrystalData;
using Microsoft.Extensions.DependencyInjection;
using Tinyhand;

// 1. Register the data and its file.
var product = new CrystalUnit.Builder()
    .ConfigureCrystal(context =>
    {
        context.AddCrystal<AppData>(new CrystalConfiguration(new LocalFileConfiguration("Data/App.tinyhand"))
        {
            SaveFormat = SaveFormat.Utf8, // Text. The default is binary.
        });
    })
    .Build(args);

// 2. Load the data.
var services = product.Context.ServiceProvider;
var control = services.GetRequiredService<CrystalControl>();
var result = await control.PrepareAndLoad(useQuery: false);
if (result.IsFailure())
{
    Console.WriteLine($"Loading failed: {result}");
    return;
}

// 3. Use the data like any other object.
var data = services.GetRequiredData<AppData>();
data.Count++;
data.Name = "Ada";
Console.WriteLine($"{data.Name}: {data.Count}");

// 4. Save everything and shut down.
await control.StoreAndRip();

[TinyhandObject(Structural = true)] // Structural: changes are detected, and saved automatically.
public partial class AppData
{
    [Key(0)]
    public partial int Count { get; set; }

    [Key(1)]
    public partial string Name { get; set; } = string.Empty;
}
```

The first run prints `Ada: 1`, and the second run prints `Ada: 2`. Log messages are also written to the console. The first start always logs the warning "The previous shutdown was not completed normally", because there is no previous shutdown.

### How it works

| Step | What CrystalData does |
| --- | --- |
| `PrepareAndLoad` | Loads the latest snapshot of each crystal. If there is no file, creates new data with default values. After a crash, applies the journal. |
| Running | Saves structural data one minute after a change, and all data every hour. Both times can be changed. |
| `StoreAndRip` | Saves everything, marks the shutdown as clean, and stops the services. |

The example creates these files:

| File | Contents |
| --- | --- |
| `Data/App.<waypoint>.tinyhand` | The snapshot. The waypoint has 39 characters: the position in the journal, the hash of the data, and the number of the crystal. |
| `CrystalData.Supplement` | The supplement file. |
| `CrystalData.Supplement.Rip` | The mark of a clean shutdown. It is deleted at the next start. |

### Basic rules

1. Register the data, build once, and use one `CrystalControl` for the whole application. Two processes, or two controls, must not use the same files.
2. Call `PrepareAndLoad` before you access any data, and check the result.
3. Use the objects that CrystalData provides. An object that you create with `new` is not saved, unless you add it to such an object.
4. Declare data types with `Structural = true`, and change them through their generated (`partial`) properties.
5. Use a [lock](#locks) if several threads use the data, or if several members must be saved together.
6. At the end, stop all changes, and then call `StoreAndRip`. Without it, the latest changes are lost, or must be restored from the journal.

## Choosing a feature

| Task | Use |
| --- | --- |
| Save one object, such as settings or a state | A structural [class](#classes) |
| Save many objects of one type | A [collection](#collections) |
| Lose as few changes as possible in a crash | A [journal](#journal) |
| Save large objects, or more data than fits in memory | [Storage points](#storage-points) |
| Keep a copy on another disk or in the cloud | [Backups](#backups), [Amazon S3](#amazon-s3) |
| Save now | `crystal.StoreData()` or `control.Store()`, see [Manual saves](#manual-saves) |
| Save several files of the same type, or register a type at run time | `CreateCrystal` or `GetOrCreateCrystal`, see [Registering and accessing data](#registering-and-accessing-data) |
| Decide what happens if data cannot be loaded | `RequiredForLoading` and `ICrystalDataQuery`, see [Loading and recovery](#loading-and-recovery) |
| Keep a limited number of values, or protect bytes against partial loss | `MonoData` and `RsCoder`, see [Other features](#other-features) |

## Defining data

### Classes

A data type is a `partial` class with `[TinyhandObject]`. Each saved member has a `[Key]`. See [Tinyhand](https://github.com/archi-Doc/Tinyhand) for the supported types and all options.

```csharp
[TinyhandObject(Structural = true)]
public partial class Player
{
    [Key(0)]
    public partial string Name { get; set; } = string.Empty; // Changes are detected.

    [Key(1)]
    public partial Position Position { get; set; } = new(); // Changes in the child are detected, too.

    [Key(2)]
    public partial int[] Scores { get; set; } = []; // Only the assignment of a new array is detected.
}

[TinyhandObject(Structural = true)]
public partial class Position
{
    [Key(0)]
    public partial int X { get; set; }

    [Key(1)]
    public partial int Y { get; set; }
}
```

| | `Structural = true` | Without it |
| --- | --- | --- |
| Automatic save | After each change (`SaveDelay`), and at every `SaveInterval` | At every `SaveInterval` |
| Journal | Yes | No |
| Storage points as members | Yes | Not intended (warning `TG056`): their data is saved as part of the object |

- Only **generated properties** report changes: `partial` properties, and fields with `[Key(0, PropertyName = "Name")]`. Changes of ordinary properties and fields are saved with the next snapshot, but do not cause one.
- Child objects need `Structural = true` and an integer key.
- Changes inside a list, an array, or a dictionary are not reported. Assign a new collection (`player.Scores = [.. player.Scores, 10]`), use a [ValueLink collection](#collections), or call `crystal.AddToSaveQueue()` after the change.
- To change a type later, add members with new keys. Do not change or reuse the keys of saved members.

### Locks

Data is saved by a background task while the application runs. Name a lock with `LockMemberName`, and the generated setters and the serialization use it:

```csharp
[TinyhandObject(Structural = true, LockMemberName = nameof(lockObject))]
public partial class Counter
{
    private readonly Lock lockObject = new();

    [Key(0)]
    public partial int Count { get; private set; }

    [Key(1)]
    public partial DateTime LastTime { get; private set; }

    public int Increment()
    {
        using (this.lockObject.EnterScope())
        {// Both members are saved together.
            this.LastTime = DateTime.UtcNow;
            return ++this.Count;
        }
    }
}
```

- A snapshot or storage file contains all or none of the changes made in one lock or scope. The [journal](#journal) records each property separately, so a crash can leave only the first changes of the last lock. The changes of one commit in a `RepeatableRead` [collection](#collections) are always restored together.
- `Lock` is reentrant, so you can set generated properties while you hold it.
- If the type has structural members (child objects, collections, or storage points), use `Arc.Threading.SemaphoreLock` instead. It is **not** reentrant: setting a generated property while you hold it waits forever.
- Never await a save of the data while you hold its lock. The save waits for the lock.
- Hold the lock only for a short time. The automatic saves of all data wait for it, unlike for the scope of a [storage point](#storage-points).

### Collections

Use [ValueLink](https://github.com/archi-Doc/ValueLink) for collections. Its source generator creates the nested class `GoshujinClass`, which owns the objects. Adding, removing, and changing objects is detected and journaled.

```csharp
[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
public partial class Item
{
    [Key(0)]
    [Link(Primary = true, Unique = true, Type = ChainType.Ordered)]
    public partial int Id { get; set; }

    [Key(1)]
    public partial string Text { get; set; } = string.Empty;
}
```

```csharp
context.AddCrystal<Item.GoshujinClass>(new CrystalConfiguration(new LocalFileConfiguration("Data/Items.th")));
```

```csharp
var items = services.GetRequiredData<Item.GoshujinClass>();
using (items.LockObject.EnterScope())
{
    items.Add(new Item { Id = 1, Text = "A" });
    if (items.IdChain.FindFirst(1) is { } item)
    {
        item.Text = "B";
    }
}
```

| `Isolation` | Use it for |
| --- | --- |
| `Serializable` | Most collections. Hold `items.LockObject` for all reads and changes. |
| `RepeatableRead` | Records that are read often. Readers get objects that never change, and writers publish a new record. |
| `ReadCommitted` | [Collections of storage points](#collections-of-storage-points), whose objects are loaded on demand. |

- Structural collections need a primary and a unique link. One link can be both.
- To use a collection as a member of another type, add this declaration to `Item`: `[TinyhandObject(External = true)] public partial class GoshujinClass;`

## Registering and accessing data

```csharp
var product = new CrystalUnit.Builder()
    .Configure(context => context.AddSingleton<MyService>()) // Your services.
    .ConfigureCrystal(context =>
    {
        context.AddCrystal<AppData>(new CrystalConfiguration(new LocalFileConfiguration("Data/App.th")));
    })
    .Build(args);
```

Register each type once with `AddCrystal<TData>`. `TData` is a class with `[TinyhandObject]` or a `GoshujinClass`. After `PrepareAndLoad`, the data is available in these ways:

| Way | Result |
| --- | --- |
| `services.GetRequiredData<TData>()` | The data |
| Constructor parameter `ICrystal<TData>` | The crystal. `crystal.Data` is the current data. |
| Constructor parameter `TData` | The data at the time of the injection |
| `control.GetCrystal<TData>()` | The registered crystal |
| `control.GetOrCreateCrystal<TData>(configuration)` | The registered crystal, or a new one that is registered now. The configuration is ignored if the crystal exists. |
| `control.CreateCrystal<TData>(configuration)` | A new, independent crystal at each call, for several files of the same type. Keep the returned object, because it cannot be found by its type. Use a different file for each crystal. |

- Create services with a constructor parameter `TData` after `PrepareAndLoad`. Services with `ICrystal<TData>` can be created earlier.
- Prefer `ICrystal<TData>` in services that live long: after `StoreAndRelease`, `crystal.Data` loads a new object, and changes of the old one are not saved.
- If you also register `TData` as a singleton, there is only one object: `StoreAndRelease` saves it, but does not remove it from memory.
- Crystals that are created at run time are loaded when `Data` is accessed first. This blocks the thread, so call `await crystal.PrepareAndLoad(useQuery: false)` before.
- To add CrystalData to an existing `UnitBuilder`, use `AddBuilder(new CrystalUnit.Builder().ConfigureCrystal(...))`. For the .NET Generic Host, see [Web applications](#web-applications).
- A type with `[TinyhandObject(UseServiceProvider = true)]` is created by the DI container. Register it, and set `TinyhandSerializer.ServiceProvider = product.Context.ServiceProvider` before `PrepareAndLoad`.

## Configuration

### Crystals

`CrystalConfiguration` contains the settings of one crystal. All properties are optional.

| Property | Default | Meaning |
| --- | --- | --- |
| `FileConfiguration` | None | The snapshot file. Without it, the data is only kept in memory. |
| `SaveFormat` | `Default` | `Binary` or `Utf8` (readable text). `Default` uses `CrystalOptions.DefaultSaveFormat`, which is binary. |
| `NumberOfHistoryFiles` | `1` | The number of snapshots to keep. A new snapshot is written before the oldest one is deleted. With `0`, a single file is overwritten: a crash can damage it, damage is not detected by a hash, and the journal is not used. |
| `SaveInterval` | 1 hour | The time between automatic saves. The minimum is 5 seconds. |
| `BackupFileConfiguration` | None | A second file, see [Backups](#backups). |
| `StorageConfiguration` | None | The directory for [storage points](#storage-points). |
| `RequiredForLoading` | `false` | Asks the [query](#loading-and-recovery) if data that was saved before cannot be loaded. |
| `IsVolatile` | `false` | Never writes the data to a file. An existing file is loaded. |

### Global options

```csharp
builder.ConfigureCrystal(context =>
{
    context.SetCrystalOptions(new CrystalOptions
    {
        DataDirectory = "Data",
        SaveDelay = TimeSpan.FromSeconds(10),
        MemoryUsageLimit = 200_000_000,
    });
});
```

| Property of `CrystalOptions` | Default | Meaning |
| --- | --- | --- |
| `DataDirectory` | Current directory | The base of relative local paths |
| `SaveDelay` | 1 minute | The time from a change to its automatic save, and from a failed save to the next attempt |
| `DefaultSaveFormat` | `Binary` | The format of crystals without a `SaveFormat` |
| `DefaultBackupDirectory` | None | Creates [backups](#backups) of all data |
| `GlobalDirectory` | `DataDirectory` | The base of `GlobalFileConfiguration` and `GlobalDirectoryConfiguration` |
| `GlobalStorage` | `Storage` directory | The storage of crystals with `GlobalStorageConfiguration.Default` |
| `MemoryUsageLimit` | 500 MiB | The limit for the data of [storage points](#memory) in memory |
| `FilerTimeout` | 3 seconds | The maximum time to wait for a file operation of a storage or an [`ISingleFiler`](#file-access) |
| `TimeoutUntilForcedRelease` | 10 seconds | The time that `StoreAndRelease` and `StoreAndRip` wait for the writers of `RepeatableRead` collections, see [Shutdown](#shutdown) |
| `MaxConcurrentUnloads` | `8` | The number of crystals that `control.Store()` and similar methods save at the same time |
| `SupplementFile`, `BackupSupplementFile` | `CrystalData.Supplement`, none | The supplement file, and its backup |

`SetCrystalOptions` replaces all options, including `DataDirectory`. If it is not called, `DataDirectory` is the data directory of Arc.Unit, which can be set with the command-line option `-DataDirectory`.

### Files and directories

| Configuration | Location |
| --- | --- |
| `LocalFileConfiguration`, `LocalDirectoryConfiguration` | A local path. Relative paths are combined with `DataDirectory`. |
| `GlobalFileConfiguration`, `GlobalDirectoryConfiguration` | A path in `CrystalOptions.GlobalDirectory`. Change this option to move all files, for example to S3. |
| `S3FileConfiguration`, `S3DirectoryConfiguration` | A path in a bucket of [Amazon S3](#amazon-s3) |
| `EmptyFileConfiguration`, `EmptyDirectoryConfiguration` | Nothing is saved |

- Use `/` as the separator on all systems. Directories are created automatically, except if they [disappear while the application is running](#automatic-saves).
- If the path is empty or ends with `/`, the name of the type is used as the file name.
- If the file name has no `.`, the extension is added: `.th` for binary data, and `.tinyhand` for text. **Write the extension** if you may change the format later. Files are read in either format, but only if their name stays the same.
- `NumberOfHistoryFiles` can be changed later. Existing data is loaded, and the files of the previous setting are deleted after the next save.

### Backups

A backup is a second copy that is written with each save. Set `BackupFileConfiguration` for one crystal, or `DefaultBackupDirectory` for all data:

```csharp
context.SetCrystalOptions(new CrystalOptions
{
    DefaultBackupDirectory = new LocalDirectoryConfiguration("E:/Backup"),
});
```

- `DefaultBackupDirectory` applies to crystals, storages, and the journal that have no backup of their own. It does not include crystals without a file, and the supplement file, which has the option `BackupSupplementFile`.
- If the main file is missing, damaged, or older than the backup, the backup is loaded and copied to the main location. With `NumberOfHistoryFiles = 0`, an older main file is not detected.
- A save succeeds only if both copies have been written. While one location fails, crystals and the journal are still written to the other one, which keeps at most one additional snapshot. Changes of storage points stay in memory and in the journal until both locations can be written.
- Journal files that are missing in one location are copied when it is available again.
- A new or emptied backup location receives each crystal with its next save, even if the data has not changed. This also applies if a crash has interrupted the latest write to the backup. Existing files of storage points are not copied.

## Saving and shutdown

### Automatic saves

A background task saves the data after `PrepareAndLoad` has succeeded:

| Time | Saved data |
| --- | --- |
| `SaveDelay` (1 minute) after a change | Structural crystals and storage points, each in its own file |
| Every `SaveInterval` (1 hour) | Each crystal with its storage points in memory, because some changes are not detected |
| Every second | The [journal](#journal) |

- A file is only written if the data has changed.
- Errors are logged, and the save is repeated after `SaveDelay`.
- A locked storage point is saved after its lock has been released. Other data does not wait for it.
- If a local directory disappears while the application is running (a disconnected disk or share, or a directory that another program has moved), the operations in it fail with `FileOperationError` or an `IOException`. The directory is not created again, and its files are not treated as lost. The saves succeed again when it has returned.

If the process ends without `StoreAndRip`, these changes can be lost:

| Data | Changes of about the last |
| --- | --- |
| Structural data with a [journal](#journal) | Second |
| Structural data without a journal, and storage points without a `StorageConfiguration`, which are never journaled | Minute (`SaveDelay`) |
| Data of [storage points](#storage-points) without a journal | Two minutes (twice `SaveDelay`), because the metadata of the storage is saved after the file |
| Other data | Hour (`SaveInterval`) |

### Manual saves

| Method | Effect |
| --- | --- |
| `await crystal.StoreData()` | Saves one crystal and its storage points, and returns a `CrystalResult`. |
| `await point.StoreData(StoreMode.StoreOnly)` | Saves the data of one storage point. Without a `StorageConfiguration`, save the crystal instead. |
| `crystal.AddToSaveQueue()`, `point.AddToSaveQueue()` | Saves the crystal, or the data of the storage point, after `SaveDelay`. Use it after changes that are not detected. |
| `await control.Store()` | Saves all crystals, storages, and the journal. |
| `await control.StoreAndRelease()` | Also removes the data from memory. It is loaded again at the next access. |
| `await control.StoreAndRip()` | Saves everything and shuts down. |

- **Release all locks and scopes of the data before you await a save.** Otherwise, the save waits forever.
- If other code can hold a scope for a long time, limit the wait with a token: `await control.Store(token)`. Locked storage points are saved last, so the other data has usually been saved when the `OperationCanceledException` is thrown. The locked data is saved in the background later.
- The methods of `CrystalControl` save everything that can be saved, and then throw an `IOException` if something failed.
- **Call `control.Store()` if everything must be on the disk.** `crystal.StoreData()` and `point.StoreData()` do not always write the journal and the metadata of the storage. Until one of them has been written, a new file of a storage point is not found after a crash.
- `crystal.StoreData()` does not include the storage points of objects in a `Serializable` collection. They have their own automatic saves, and `control.Store()` includes them.
- Stop other changes before `StoreAndRelease`: a change that is in progress when the data is removed can be lost, except in storage points and `RepeatableRead` collections. Completed changes are saved. Storage points that other threads load in the meantime stay in memory.

### Shutdown

`StoreAndRip` must be the last operation on the data. This example handles Ctrl+C and `SIGTERM`:

```csharp
using System.Runtime.InteropServices;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Do not end the process yet.
    cancellation.Cancel();
};
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, x =>
{
    x.Cancel = true;
    cancellation.Cancel();
});

await RunAsync(cancellation.Token); // Your processing. It returns after the cancellation, and does not throw.

try
{
    await control.StoreAndRip();
}
catch (IOException ex)
{// Some data could not be saved. Correct the cause, and call StoreAndRip() again.
    Console.WriteLine(ex.Message);
}
```

- As soon as `StoreAndRip` starts, storage points can no longer be locked (`DataScopeResult.Shutdown`). It waits until the existing scopes are disposed. Storage points without a `StorageConfiguration` can still be locked, but their changes can be lost.
- It waits up to `TimeoutUntilForcedRelease` for the writers of `RepeatableRead` collections. Changes that are committed later are not saved.
- The shutdown is marked as clean only if everything was saved. Otherwise, the next start applies the journal.
- Crystals that were created with `isUnmanaged: true` are not saved by `StoreAndRip`. Save them before.
- Do not use the data, the crystals, or the control afterwards.
- [Advanced/Program.cs](https://github.com/archi-Doc/CrystalData/blob/main/Advanced/Program.cs) also handles closing the console window.

## Journal

Without a journal, a crash loses the changes made after the last snapshot. A journal records each change of structural objects, and is written to its files every second. One journal is used for all crystals. After a crash, `PrepareAndLoad` applies it to the snapshots.

```csharp
builder.ConfigureCrystal(context =>
{
    context.SetJournal(new SimpleJournalConfiguration(new LocalDirectoryConfiguration("Data/Journal")));
    context.AddCrystal<Counter>(new CrystalConfiguration(new LocalFileConfiguration("Data/Counter.th"))
    {
        NumberOfHistoryFiles = 3,
    });
});
```

- A crystal uses the journal if its type is structural, `NumberOfHistoryFiles` is at least 1, and `IsVolatile` is `false`. A storage point also needs a `StorageConfiguration`.
- Keep several history files: a damaged snapshot is rebuilt from an older one and the journal, as long as the journal still contains all changes since then.

**Large changes**: a single change of more than 16 KB is not journaled. A warning is logged, and the crystal or the data of the storage point is saved within about a second instead. If the process ends before this, the change and the later changes of the same data are lost. Keep large objects in [storage points](#storage-points): new data from `Set` or a factory works in the same way, but logs no error.

**Size**: the journal is limited to 256 MB.

- The oldest files are deleted, but only after all changes in them have been saved in snapshots and storage files. If necessary, data is saved earlier than usual.
- To set another limit, use `new SimpleJournalConfiguration(directory, journalCapacityInMBs: 1024)`. 256 is the minimum, and `int.MaxValue` keeps all files. A backup of the journal has the same limit.
- The journal can exceed the limit while data cannot be saved, for example because a storage point stays locked after a change. A warning is logged if the journal becomes twice as large.

**Crystals that are created at run time** are restored after a crash when they are loaded:

- Load them before the next clean shutdown. It gives up the changes that have not been applied. If only such crystals use a storage, a storage point that was saved shortly before the crash can then lose all its data.
- The journal files with their changes are kept until they are loaded.
- If a crystal cannot be loaded, the next shutdown is not marked as clean, so its changes can still be restored later.

## Storage points

The data of a `StoragePoint<TData>` has its own file in a storage directory. It is loaded at the first access, and released when too much memory is used. `TData` is any class that Tinyhand can serialize, including `byte[]`, `string`, and a `GoshujinClass`.

```csharp
[TinyhandObject(Structural = true)] // Required for types that contain a storage point.
public partial class Document
{
    [Key(0)]
    public partial string Title { get; set; } = string.Empty;

    [Key(1)]
    public partial StoragePoint<Content> Content { get; set; } = new();
}

[TinyhandObject(Structural = true)]
public partial class Content
{
    [Key(0)]
    public partial string Text { get; set; } = string.Empty;
}
```

```csharp
context.AddCrystal<Document>(new CrystalConfiguration(new LocalFileConfiguration("Data/Document.th"))
{
    StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("Data/Storage"))
    {
        NumberOfHistoryFiles = 2, // The versions of each storage point to keep: 1 (default) to 3.
    },
});
```

- Several crystals can use the same storage directory, even if its path is written differently. Use the same settings for it in all of them.
- Without a `StorageConfiguration`, the data is saved as part of the crystal, and is not journaled.
- You can add a `StorageConfiguration` to a crystal that already has data. The data of each point is then moved to its own file when it is accessed, or when the crystal is saved. The previous snapshot of the crystal is kept until the moved data has been saved, so a crash does not lose it.

### Reading and changing

```csharp
var document = services.GetRequiredData<Document>();

// Change the data in a scope, which locks the storage point.
using (var scope = await document.Content.TryLock(AcquisitionMode.GetOrCreate))
{
    if (scope.IsValid)
    {
        scope.Data.Text = "Hello";
    }
    else
    {
        Console.WriteLine($"Not locked: {scope.Result}");
    }
}

// Read the data.
var content = await document.Content.TryGet();
Console.WriteLine(content?.Text); // Hello
```

| Method | Description |
| --- | --- |
| `TryGet()` | Returns the data without locking it. Returns null if there is no data, or if it could not be loaded before the timeout. Never creates data. |
| `TryLock(mode)` | Loads and locks the data. Always check `IsValid`, and dispose the scope. |
| `PinData()` | Loads or creates the data, and keeps it in memory. It does not lock the data. |
| `Set(data)` | Replaces the data. Prefer `TryLock`, because other code can still use the old object. |
| `StoreData(mode)`, `AddToSaveQueue()`, `DeleteData()` | See [Manual saves](#manual-saves) and [Deleting](#deleting). |

| `AcquisitionMode` | The data exists | The data does not exist |
| --- | --- | --- |
| `GetOrCreate` (default) | `Retrieved` | `Created` |
| `GetOnly` | `Retrieved` | Fails: `NotFound` |
| `CreateOnly` | Fails: `AlreadyExists` | `Created` |

- `scope.Result` is one of the values in this table, or `Timeout`, `Obsolete`, `NotLockable`, or `Shutdown`.
- `Obsolete`: the point was deleted, or it has never been used, and the object that contains it has been released (by `StoreAndRelease`, or because of `MemoryUsageLimit`). In the second case, get the point again, for example from `crystal.Data`.
- The timeout is 1 second (`ValueLinkSettings.LockTimeout`). Other overloads accept a timeout and a cancellation token.
- `TryGet` returns the live object. While another thread changes it in a scope, you can see a part of the changes. To read consistent data, use `TryLock(AcquisitionMode.GetOnly)`.
- `DataScope<TData>` is a mutable struct: do not copy it. A scope can be held across `await`, but not while you save the point or the crystal that contains it.
- If you lock a parent and a child, always lock the parent first.
- If `TData` is not structural, such as `byte[]` or `List<int>`, changes in a scope are not detected. Call `AddToSaveQueue()` after the change.

### Collections of storage points

To load each object of a collection on demand, derive a class from `StoragePoint<TData>`, and use the isolation level `ReadCommitted`:

```csharp
[TinyhandObject(Structural = true)]
public partial class User
{
    [Key(0)]
    public partial string Name { get; set; } = string.Empty;
}

[TinyhandObject(Structural = true)]
[ValueLinkObject(Isolation = IsolationLevel.ReadCommitted)]
public partial class UserPoint : StoragePoint<User>
{
    [Key(1)] // Key 0 is reserved for StoragePoint.
    [Link(Primary = true, Unique = true, Type = ChainType.Unordered)]
    public int Id { get; private set; }
}
```

```csharp
context.AddCrystal<UserPoint.GoshujinClass>(new CrystalConfiguration(new LocalFileConfiguration("Data/Users.th"))
{
    StorageConfiguration = new SimpleStorageConfiguration(new LocalDirectoryConfiguration("Data/Storage")),
});
```

```csharp
var users = services.GetRequiredData<UserPoint.GoshujinClass>();
using (var scope = await users.TryLock(1, AcquisitionMode.GetOrCreate))
{// Finds or creates the point with Id = 1, and locks its data.
    if (scope.IsValid)
    {
        scope.Data.Name = "Ada";
    }
}

foreach (var point in users.GetArray())
{
    var user = await point.TryGet();
    Console.WriteLine($"{point.Id}: {user?.Name}"); // 1: Ada
}

await users.Delete(1);
```

- The keys and links are always in memory. Only the data (`User`) is loaded on demand.
- A derived class always needs a `StorageConfiguration`. **Without it, the data is not saved.**
- Objects are added with `TryLock` and removed with `Delete`. There is no `Add`, `Remove`, or `foreach`.

### Memory

- When the data of all storage points exceeds `MemoryUsageLimit`, data that has not been used recently is saved and removed from memory. Locked and pinned data stays, so the limit can be exceeded.
- The limit is compared with an estimate, `control.StorageControl.MemoryUsage`: the serialized size of the data when it was loaded, set, or saved (at least 256 bytes). New default data counts 256 bytes. Later changes count after the next save.
- Do not keep a reference to the data after the scope, and do not change the data outside a scope. After the data has been released, changes of the old object are not saved. Call `TryGet` or `TryLock` again, which is fast for data in memory.
- To unpin data, lock it and call `scope.SetControlState(DataControlState.None)`.
- If a `RepeatableRead` collection in the data has a writer while the data is being released, it rejects new writers (`TryLock` returns null) until this writer has finished. Then the data is loaded again at the next access. A collection that is the data itself, such as `StoragePoint<Item.GoshujinClass>`, still accepts writers.

### Deleting

- `await point.DeleteData()` waits until the point is not locked, and deletes its files and the storage points in its data. In a scope, call `await scope.UnlockAndDelete()` instead. The point cannot be used again: assign a new `StoragePoint<TData>`.
- `DeleteData(forceDeleteAfter)` ignores locks after this UTC time. If the file of the point cannot be read, `DeleteData` throws an `IOException`, because it cannot find the storage points in the data. Call it again.
- Assigning a new storage point, or removing an object from a `Serializable` collection, does **not** delete the files. Call `DeleteData()` before.
- `Delete(key)` of a `ReadCommitted` collection, and `Delete()` of a `RepeatableRead` writer, also delete the files.

## Loading and recovery

`PrepareAndLoad` checks the hash of the files, and selects the best available data:

| Situation | Behavior |
| --- | --- |
| The previous shutdown was not clean | Applies the journal to the snapshots. |
| The latest snapshot is missing or damaged | Loads an older snapshot or the backup, and applies the journal. Without a journal, the changes since the older snapshot are lost. |
| The backup is newer than the main file | Loads the backup. |
| No snapshot can be used | Creates new data with default values, and saves it. |
| The file of a storage point is missing or damaged | Restores it from the backup, or from an older version and the journal. |
| A journal file is missing or damaged | Applies the changes before it, see [Lost changes](#lost-changes). |
| A file exists but cannot be read, for example because another program locks it | Returns a failure, unless the backup or the journal contains the latest data. Nothing is replaced or lost, and `PrepareAndLoad` can be called again. |

`PrepareAndLoad` returns `Success` in all cases except the last one, also if older or new data is used. Damaged snapshots are logged as errors. To decide this yourself, see [Queries](#queries).

The last row also applies to the supplement file, and to journal files that are required. If a journal file can never be read, delete it to make the start possible: it is then treated as missing.

`PrepareAndLoad(loadCrystals: false)` does not load the crystals after a clean shutdown. They are loaded at the first access, or by `await control.LoadAllCrystals()`.

### Lost changes

In these cases, some journaled changes cannot be restored. An error is logged, except for the latest journal files:

| Lost | Consequence |
| --- | --- |
| The latest snapshot or storage file, if the journal does not contain all changes since the older one. They can have been deleted because of the size of the journal, too large for it, or lost in an earlier crash. | The older version is used, at most with the changes before the first missing one. |
| The latest metadata of a storage (`Map.*`), if journal files have been deleted because of the size of the journal since the previous metadata | Storage points that were saved in the meantime use an older file, or have no data, although their files still exist. A backup avoids this. |
| A journal file | The changes in it are lost, and also the later changes of the same data, unless the data has been saved since then. Other data is not affected. |
| The latest journal files | The changes in them are lost **without an error**, because this looks like a crash before the files were written. New storage files that are only recorded in them are deleted, too. |
| A journal file with the location of a new storage file | The previous version of the storage point is used. If only one version is kept, it has already been deleted, and the storage point has no data. **Keep at least 2 versions** (`NumberOfHistoryFiles` of the storage). |

### Deleted files

**Snapshots that are damaged or cannot be deserialized are deleted.** Copy the files before you change a data type in an incompatible way, for example the type of a member.

**Unlisted storage files are deleted after a crash.** If the application crashes while a storage point is being saved, a new file can remain that is not listed in the metadata of the storage. The background task finds and deletes such files after the next start, also in the backup.

- Files that were written shortly before the start (`SaveDelay` plus about one minute) are kept until the start after the next crash.
- Nothing is deleted if the unlisted files can contain the latest data: the metadata of the storage has been lost or is outdated, a listed file is missing, the journal has no files although the metadata lists some, or records that are needed for the recovery are missing or damaged. The file `KeepUnlistedFiles.txt` in the storage directory and in its backup shows this. Delete it in both directories if you do not need the unlisted files.
- Without a journal, files of storage points that were saved or deleted shortly before the crash can remain, although nothing refers to them. With a journal, this only applies to points that were added less than about a second after a change of more than 16 KB in the object that contains them.
- To restore a storage from your own copy, restore the whole directory. The metadata does not match newer or older files.

### Queries

`PrepareAndLoad(useQuery: false)` works as described above, and never waits for input. With `useQuery: true` (the default), CrystalData asks the registered `ICrystalDataQuery` in some cases. The default implementation asks on the **console**, so use `false` or your own query in services and tests.

| Method of `ICrystalDataQuery` | Called if |
| --- | --- |
| `FailedToLoad` | A snapshot cannot be read, or a crystal with `RequiredForLoading = true` was saved before, but no valid data is found. `Continue` uses an older snapshot, or creates new data. `Abort` lets `PrepareAndLoad` fail. |
| `LoadBackup` | The backup is newer than the main file. |

**To make sure that valuable data is never replaced with default values**, combine three settings:

```csharp
using Arc.Unit;
using CrystalData;
using CrystalData.UserInterface;
using Microsoft.Extensions.DependencyInjection;

var product = new CrystalUnit.Builder()
    .Configure(context => context.AddSingleton<ICrystalDataQuery, AbortQuery>()) // 1. Your query.
    .ConfigureCrystal(context =>
    {
        context.AddCrystal<AppData>(new CrystalConfiguration(new LocalFileConfiguration("Data/App.th"))
        {
            RequiredForLoading = true, // 2. Ask if saved data cannot be loaded.
        });
    })
    .Build(args);

var control = product.Context.ServiceProvider.GetRequiredService<CrystalControl>();
var result = await control.PrepareAndLoad(useQuery: true); // 3. Use the query.

public class AbortQuery : ICrystalDataQuery
{
    public Task<AbortOrContinue> FailedToLoad(FileConfiguration configuration, CrystalResult result)
        => Task.FromResult(AbortOrContinue.Abort);

    public Task<YesOrNo> LoadBackup(string path)
        => Task.FromResult(YesOrNo.Yes);
}
```

If `PrepareAndLoad` fails, do not access the data: `crystal.Data` loads it **without the query**, and saves new data if there is no valid file.

The supplement file contains the information that the data was saved before, for the last 100 combinations of type name and file. Set `CrystalOptions.BackupSupplementFile`, too, in case it is lost.

## Amazon S3

Use an S3 configuration for the file, the storage, the journal, or the backup, and register the access key of the bucket before `PrepareAndLoad`:

```csharp
context.AddCrystal<AppData>(new CrystalConfiguration(new S3FileConfiguration("my-bucket", "app/App.th")));
```

```csharp
var storageKey = services.GetRequiredService<IStorageKey>();
if (AccessKeyPair.TryParse(Environment.GetEnvironmentVariable("APP_S3_KEY") ?? string.Empty, out var accessKeyPair))
{// "AccessKeyId=SecretAccessKey"
    storageKey.AddKey("my-bucket", accessKeyPair);
}

var result = await control.PrepareAndLoad(useQuery: false); // NoAccess: the key is missing or not accepted.
```

- The region and the endpoint come from the settings of the AWS SDK, such as the environment variables `AWS_REGION` and `AWS_ENDPOINT_URL_S3`.
- The key can be replaced at any time with `AddKey`. The next request uses the new one.
- The key needs permission to get, put, delete, and list objects. At the start, a small object `Write.test` is written to each directory to check the access.
- Do not write keys in the source code, and do not log an `AccessKeyPair`: `ToString()` contains the secret.
- The supplement file is local by default. To store it in S3, too, set `CrystalOptions.SupplementFile`.

## Other features

### Changing the configuration at run time

```csharp
crystal.ConfigureFile(new LocalFileConfiguration("Moved/App.tinyhand")); // Or Configure, ConfigureStorage.
await crystal.PrepareAndLoad(useQuery: false); // Prepares the new file, and keeps the data in memory.
await crystal.StoreData(); // Writes the new file. Until then, a crash loses the changes, even with a journal.
```

- The old files stay, and the files of a storage are not moved. If the data is not in memory, it is loaded from the new file.
- `control.SaveConfigurations(file)` writes the configurations of the registered crystals to a text file, and `control.LoadConfigurations(file)` applies such a file. Call it before `PrepareAndLoad`. `control.ResetConfigurations()` restores the registered configurations.

### Deleting a crystal

`await crystal.Delete()` deletes the snapshots, the backups, and the **whole storage directory** of a crystal. `control.DeleteAll()` does this for all crystals.

- If other crystals use the same storage directory, their storage points are deleted, too. Only their data that is in memory is saved again.
- If the storage directory is `DataDirectory` or contains it, only the files of the storage are deleted.
- Afterwards, `Data` returns temporary data with default values, which is not saved. If the crystal has a storage, its storage points are `Obsolete`. To use the crystal again, [configure, prepare, and save it](#changing-the-configuration-at-run-time).
- After `Store` or `StoreAndRip`, the next start creates new data, and does not call `FailedToLoad` for the deleted files.

### MonoData

`MonoData<TKey, TValue>` is a thread-safe collection with a fixed capacity. When it is full, the oldest entry is removed.

```csharp
var cache = new MonoData<int, string>(2);
cache.Set(1, "A");
cache.Set(2, "B");
cache.Set(3, "C"); // Removes 1.
Console.WriteLine(cache.TryGet(1, out _)); // False
```

- Setting an existing key makes the entry the newest one. Reading does not.
- The default capacity is 0, which keeps nothing. Set it in the constructor or with `SetCapacity`.
- It can be a member of a data type, but its changes are not reported to the crystal.

### RsCoder

`RsCoder` splits bytes into data shards and parity shards (Reed-Solomon code). As many shards as there are parity shards can be lost. It is a utility for your own code. CrystalData does not apply it to files.

```csharp
byte[] data = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
var coder = new RsCoder(4, 2); // 4 data shards and 2 parity shards.
byte[] encoded = coder.Encode(data);

var available = new bool[coder.ShardCount];
Array.Fill(available, true);
available[0] = available[3] = false; // Two shards are lost.

byte[] decoded = coder.Decode(encoded, available, data.Length); // The same as data.
```

Keep the original length. The coder does not find damaged shards, so also keep a hash of each shard.

### File access

You can read and write other files with the same configurations:

```csharp
using System.Text;
using Arc.Collections;

var (filer, _) = await control.ResolveAndPrepareAndCheckSingleFiler<MyService>(new LocalFileConfiguration("Data/Note.txt"));
if (filer is not null)
{
    await filer.WriteAsync(0, BytePool.RentedReadOnlyMemory.CreateFrom("Hello"u8.ToArray()));

    var readResult = await filer.ReadAsync(0, -1); // From offset 0 to the end.
    if (readResult.IsSuccess)
    {
        Console.WriteLine(Encoding.UTF8.GetString(readResult.Data.Span)); // Hello
        readResult.Return(); // Returns the pooled memory. Call it once.
    }
}
```

## Results and exceptions

Most methods return a `CrystalResult`. Check it with `IsSuccess()` or `IsFailure()`.

| `CrystalResult` | Meaning |
| --- | --- |
| `Success` | Completed. |
| `NotPrepared` | The crystal has not been loaded, so there is nothing to save. |
| `Deleted` | The crystal was deleted. |
| `DataIsLocked`, `DataIsObsolete` | The data could not be released, because it is in use or was replaced. |
| `NotFound` | The file does not exist. |
| `CorruptedData`, `DeserializationFailed` | The file is damaged, or does not contain the data type. |
| `SerializationFailed` | The data could not be serialized, for example because it was changed at the same time. |
| `FileOperationError`, `Aborted` | A file operation failed, or its timeout expired. |
| `NoAccess` | The directory or the bucket cannot be used. The log contains its name and the data type. |
| `NoPartialWriteSupport` | S3 can only write whole objects. |
| `NotStarted`, `Started` | States of methods that do not wait, such as `WriteAndForget`. `Started` does not mean that the operation has succeeded. |

| Exception | Thrown by |
| --- | --- |
| `InvalidOperationException` | Access to data before `PrepareAndLoad`, access to a type that is not registered, and `PinData` of a storage point that is deleted or `Obsolete` |
| `IOException` | `Store`, `StoreAndRelease`, `StoreAndRip`, and `LoadAllCrystals` if something fails; `crystal.Data` if the data cannot be loaded; `TryGet`, `TryLock`, `PinData`, `StoreData`, and `DeleteData` of a storage point if a file cannot be read or written |
| `OperationCanceledException` | The saves with a canceled token. `TryGet` and `TryLock` return null or `Timeout` instead. |

## Cautions

### Common mistakes

| Mistake | Result | Correct way |
| --- | --- | --- |
| Ignoring the result of `PrepareAndLoad` | The application can continue with new default data | Stop, or try again |
| Ending the process without `StoreAndRip` | The latest changes are lost | See [Shutdown](#shutdown) |
| Forgetting `Structural = true` or `partial` properties | Changes are saved only every hour, and not journaled | Use structural types and generated properties |
| Changing a list in place: `data.List.Add(x)` | The change is not detected | See [Classes](#classes) |
| Awaiting a save in a scope or in a lock of the same data | The save never completes | Save after the scope |
| Keeping a scope for a long time | The changes of this data are not saved, and `Store` waits for it | Dispose the scope as soon as possible |
| Not checking `scope.IsValid` | `scope.Data` is null, for example after a timeout | `if (scope.IsValid)` |
| Keeping the data of a storage point after the scope | Later changes are not saved | Lock the point again |
| Using a derived storage point without a `StorageConfiguration` | The data is not saved | Configure a storage |
| Calling `PrepareAndLoad()` without arguments in a service | It can wait for input on the console | Pass `useQuery: false`, or register a query |
| Changing `SaveFormat` for a path without an extension | The file name changes, and the old data is not loaded | Write the extension in the path |
| Two controls with the same `DataDirectory` | They overwrite each other's supplement file | Give each control its own `DataDirectory` |

### Limits

- **No transactions**: snapshots, storage files, the journal, and backups are written one after another. After a failure, some of them can be newer than others.
- **One process**: files cannot be shared between processes or controls.
- **Power failure**: a completed write can still be in the cache of the operating system. Use backups for important data.
- **Deeply nested data**, such as a linked list of thousands of objects, can be saved, but it can be too deep to be loaded. A change in the journal is restored only up to a depth of 256.
- Custom journal records (`ITinyhandCustomJournal`) are not restored for the object that a storage point refers to. Use them in a member of this object.

## Other information

### Web applications

Use a builder as the DI container of ASP.NET Core or the .NET Generic Host:

```csharp
using Arc.Unit;
using CrystalData;

var unitBuilder = new CrystalUnit.Builder()
    .ConfigureCrystal(context =>
    {
        context.AddCrystal<Counter>(new CrystalConfiguration(new LocalFileConfiguration("Data/Counter.th")));
    });

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseServiceProviderFactory(new UnitServiceProviderFactory(unitBuilder));
var app = builder.Build();

app.MapGet("/", (ICrystal<Counter> crystal) => $"Visits: {crystal.Data.Increment()}");

var control = app.Services.GetRequiredService<CrystalControl>();
var result = await control.PrepareAndLoad(useQuery: false);
if (result.IsFailure())
{
    throw new InvalidOperationException($"Loading failed: {result}");
}

await app.StartAsync();
await app.WaitForShutdownAsync(); // Not RunAsync(), which disposes the services before it returns.
await control.StoreAndRip();
```

If `ILogger` is ambiguous, add `<Using Remove="Microsoft.Extensions.Logging" />` to an `ItemGroup` in the project file.

### Logging

CrystalData uses the log of [Arc.Unit](https://github.com/archi-Doc/Arc.Unit). By default, all messages are written to the console. To write only warnings and errors:

```csharp
builder.Configure(context =>
{
    context.ClearLogOutputResolvers();
    context.AddLogOutputResolver(x =>
    {
        if (x.LogLevel >= LogLevel.Warning)
        {
            x.SetOutput<ConsoleLogOutput>();
        }
    });
});
```

The messages are in English. To get them in Japanese, call `HashedString.TrySetCurrentCulture("ja")` (namespace `Tinyhand`) after `Build()`.

### NativeAOT

```shell
dotnet publish -c Release -r win-x64 -p:PublishAot=true
```

No other setup is needed. Register the types with the generic methods `AddCrystal`, `CreateCrystal`, and `GetOrCreateCrystal`. CI publishes and runs QuickStart as a native executable.

### Performance

Measured on .NET 11 with 2,000 storage points, a journal, and local files. To repeat the measurement, run `dotnet run -c Release --project Benchmark/Benchmark.csproj -- quick`.

| Operation | Time | Allocation |
| --- | ---: | ---: |
| Change a journaled property | 33 ns | 0 B |
| Get the data of a storage point in memory | 4 ns | 0 B |
| Lock a storage point in memory and change it | 80 ns | 0 B |
| Load a storage point from its file | 68 µs | 1,386 B |
| Save a changed storage point | 246 µs | 964 B |
| `control.Store()` after changing 100 of the storage points | 12.6 ms | 229 KB |

A crystal is always saved as a whole. Move large or independent parts to storage points, so that a small change does not write everything.

### Samples and documents

- [QuickStart](https://github.com/archi-Doc/CrystalData/tree/main/QuickStart): a small application.
- [Advanced](https://github.com/archi-Doc/CrystalData/tree/main/Advanced): backups, journals, paths, dependency injection, save timing, and storage points.
- [Persistence review](https://github.com/archi-Doc/CrystalData/blob/main/docs/persistence-review.md): the guarantees, corrections, compatibility with earlier versions, tests, and remaining limits.
- All public members have documentation comments. The package contains them in `lib/net11.0/CrystalData.xml`.

### Build and tests

```shell
dotnet build CrystalData.slnx -c Release
dotnet test CrystalData.slnx -c Release
```

The tests use temporary local files and an S3 server in the same process. They also restore data after simulated crashes with random operations. Environment variables extend them:

| Variable | Effect |
| --- | --- |
| `CRYSTALDATA_RANDOM_SEEDS` | Number of random patterns for each case (default: 2 or 3) |
| `CRYSTALDATA_RANDOM_OFFSET` | Number of the first pattern, to test other ones |
| `CRYSTALDATA_STRESS_MILLISECONDS` | Duration of each case of the stress tests |

If `ModelRecoveryTest` fails, the message contains a seed. This Python script finds the few steps that are necessary for the failure:

```shell
python xUnitTest/reduce.py <seed>
```

To measure the code coverage:

```shell
dotnet tool install dotnet-coverage --tool-path artifacts/tools
artifacts/tools/dotnet-coverage collect "dotnet test CrystalData.slnx -c Release --no-build --no-restore" -f cobertura -o artifacts/coverage.cobertura.xml
```

### Crash test

`CrashTest` starts processes that change and save data with several threads, terminates them at random times, and verifies what the next process restores: no change that was saved is missing, each state existed, and no files accumulate. Run it after a change of the code for saving, the journal, or the recovery. It is not a part of the solution build, `dotnet test`, or CI.

```shell
dotnet run -c Release --project CrashTest/CrashTest.csproj
dotnet run -c Release --project CrashTest/CrashTest.csproj -- --rounds 200 --verbose
dotnet run -c Release --project CrashTest/CrashTest.csproj -- --config "journal=0,backup=1"
```

- By default, 14 configurations are tested with 50 sessions each, which takes a few minutes. `--help` shows all options.
- The exit code is 0 if there was no violation, 1 if there were violations, and 2 if an option is invalid. After a violation, the logs and the files before the last sessions are kept in the displayed directory.
- To test an upgrade, build the program with an earlier version of the library, whose source is in another directory, and pass it with `--old`. It executes the first sessions; the violations that they find are marked with "old version". A lost change is found when the data is read, so the first sessions of this version can also find violations of the earlier one.

```shell
dotnet build CrashTest/CrashTest.csproj -c Release -o artifacts/crashtest-old -p:CrystalDataProject=C:/old/CrystalData/CrystalData.csproj
dotnet run -c Release --project CrashTest/CrashTest.csproj -- --old artifacts/crashtest-old/CrashTest.exe
```

### License

[MIT](https://github.com/archi-Doc/CrystalData/blob/main/LICENSE)
