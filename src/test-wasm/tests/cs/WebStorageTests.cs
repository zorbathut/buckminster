using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Host;
using Buckminster.Host.Web.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The storage folders on the web (src/host-web/js/library_buckminster_storage.js), against the browser's own database: what a game writes with plain file calls is there when the page opens the storage again. Opening it again in the same page stands in for a reload here; the page smoke of src/test-projects/fixture-app really reloads.
[TestFixture]
[RequiresBrowser]
[NonParallelizable]
public partial class WebStorageTests
{
    private const string Module = "buckminster-web-storage-test";

    private const string Script = """
        const storage = globalThis.buckminsterStorage;
        export function open(id) { return storage.open(id); }
        export function takeProblems() { return storage.takeProblems().join('\n'); }
        export function settled() { return storage.settled(); }
        // What the browser holds at `path`, once settled.
        export async function stored(id, path) {
            await settled();
            return await new Promise((resolve, reject) => {
                const request = indexedDB.open('buckminster.' + id);
                request.onerror = () => reject(request.error);
                request.onsuccess = () => {
                    const got = request.result.transaction('files').objectStore('files').get(path);
                    got.onsuccess = () => { request.result.close(); resolve(got.result === undefined ? 'nothing' : got.result.contents === undefined ? 'a folder' : new TextDecoder().decode(got.result.contents)); };
                };
            });
        }
        const realOpen = indexedDB.open;
        const realTransaction = IDBDatabase.prototype.transaction;
        export function refuseOpening(refuse) { IDBFactory.prototype.open = refuse ? () => { throw new Error('refused to open'); } : realOpen; }
        export function refuseWriting(refuse) { IDBDatabase.prototype.transaction = refuse ? () => { throw new Error('refused to write'); } : realTransaction; }
        // The browser out of room for one file, so many times: a whole transaction fails that holds it.
        const realPut = IDBObjectStore.prototype.put;
        export function refuseFile(path, times) {
            IDBObjectStore.prototype.put = function (record, key) {
                const request = realPut.call(this, record, key);
                if (key === path && times > 0) { times--; request.onsuccess = () => this.transaction.abort(); this.transaction.commit = () => {}; }
                return request;
            };
        }
        // What the browser is asked to store between a call with true and one with false, folders aside.
        let asked = null;
        export function countAsked(start) {
            if (start) {
                asked = [];
                IDBObjectStore.prototype.put = function (record, key) { if (record.contents) { asked.push(key); } return realPut.call(this, record, key); };
                return '';
            }
            IDBObjectStore.prototype.put = realPut;
            return asked.sort().join(' ');
        }
        export function microtask() { return Promise.resolve(); }
        export function setHidden(hidden) {
            if (hidden) { Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'hidden' }); } else { delete document.visibilityState; }
        }
        // Something going wrong partway through a transaction's making.
        export function breakFile(path) {
            IDBObjectStore.prototype.put = path === '' ? realPut : function (record, key) {
                if (key === path) { throw new Error('broke partway'); }
                return realPut.call(this, record, key);
            };
        }
        // Another tab: what it does to the same database.
        function other(id, act) {
            return new Promise((resolve, reject) => {
                const request = indexedDB.open('buckminster.' + id);
                request.onerror = () => reject(request.error);
                request.onsuccess = () => {
                    const transaction = request.result.transaction('files', 'readwrite');
                    act(transaction.objectStore('files'));
                    transaction.oncomplete = () => { request.result.close(); resolve(); };
                };
            });
        }
        export function otherRemoves(id, path) { return other(id, (files) => files.delete(path)); }
        export function otherStores(id, path) { return other(id, (files) => files.put({ modified: 0, contents: new Uint8Array([120]) }, path)); }
        export function remove(id) { return new Promise((resolve) => { const request = indexedDB.deleteDatabase('buckminster.' + id); request.onsuccess = resolve; request.onerror = resolve; }); }
        """;

    [JSImport("open", Module)]
    private static partial Task Open(string id);

    [JSImport("takeProblems", Module)]
    private static partial string TakeProblems();

    [JSImport("settled", Module)]
    private static partial Task Settled();

    [JSImport("stored", Module)]
    private static partial Task<string> Stored(string id, string path);

    [JSImport("refuseOpening", Module)]
    private static partial void RefuseOpening(bool refuse);

    [JSImport("refuseWriting", Module)]
    private static partial void RefuseWriting(bool refuse);

    [JSImport("refuseFile", Module)]
    private static partial void RefuseFile(string path, int times);

    [JSImport("countAsked", Module)]
    private static partial string CountAsked(bool start);

    [JSImport("microtask", Module)]
    private static partial Task Microtask();

    [JSImport("setHidden", Module)]
    private static partial void SetHidden(bool hidden);

    [JSImport("breakFile", Module)]
    private static partial void BreakFile(string path);

    [JSImport("otherRemoves", Module)]
    private static partial Task OtherRemoves(string id, string path);

    [JSImport("otherStores", Module)]
    private static partial Task OtherStores(string id, string path);

    [JSImport("remove", Module)]
    private static partial Task Remove(string id);

    // A game's storage, empty, for the length of one test.
    private sealed class Opened : IAsyncDisposable
    {
        private readonly object? originalId = AppContext.GetData(Storage.Option);

        public string Id { get; } = "test." + Guid.NewGuid().ToString("N");

        public static async Task<Opened> Begin()
        {
            await JSHost.ImportAsync(Module, "data:text/javascript;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Script)));
            Opened opened = new Opened();
            AppContext.SetData(Storage.Option, opened.Id);
            HostStorage.SetKept(Native.WebStorageKept);
            await Open(opened.Id);
            Assert.That(TakeProblems(), Is.Empty);
            return opened;
        }

        public async Task Reopen()
        {
            await Settled();
            await Open(Id);
            Assert.That(TakeProblems(), Is.Empty);
        }

        public async ValueTask DisposeAsync()
        {
            RefuseOpening(false);
            RefuseWriting(false);
            RefuseFile("", 0);
            TakeProblems();
            AppContext.SetData(Storage.Option, originalId);
            HostStorage.SetKept(() => true);
            // Closes this test's database, which would else be made again as it is deleted.
            await Open("test.none");
            await Remove(Id);
        }
    }

    private static string Listing(string folder)
    {
        return string.Join(" ", Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path)).Order(StringComparer.Ordinal));
    }

    [Test]
    public async Task Written_IsKept()
    {
        await using Opened storage = await Opened.Begin();
        string save = Path.Combine(Storage.SavesDirectory, "slots", "one.save");
        Storage.Write(save, "saved"u8);
        File.WriteAllText(Path.Combine(Storage.DeviceDirectory, "options"), "optioned");
        Assert.That(Storage.AreKept, Is.True);
        await storage.Reopen();
        Assert.That(File.ReadAllText(save), Is.EqualTo("saved"));
        Assert.That(File.ReadAllText(Path.Combine(Storage.DeviceDirectory, "options")), Is.EqualTo("optioned"));
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("slots slots/one.save"), "no partial file is left");
    }

    [Test]
    public async Task Changes_AreKept()
    {
        await using Opened storage = await Opened.Begin();
        string saves = Storage.SavesDirectory;
        foreach (string name in new[] { "overwritten", "shortened", "appended", "removed", "renamed", "replaced", "untouched" })
        {
            File.WriteAllText(Path.Combine(saves, name), "before, and longer");
        }
        Directory.CreateDirectory(Path.Combine(saves, "folder", "inner"));
        File.WriteAllText(Path.Combine(saves, "folder", "inner", "file"), "moved along");
        Directory.CreateDirectory(Path.Combine(saves, "gone"));
        await storage.Reopen();
        File.WriteAllText(Path.Combine(saves, "overwritten"), "after");
        using (FileStream file = new FileStream(Path.Combine(saves, "shortened"), FileMode.Open))
        {
            file.SetLength(6);
        }
        File.AppendAllText(Path.Combine(saves, "appended"), ", after");
        File.Delete(Path.Combine(saves, "removed"));
        File.Move(Path.Combine(saves, "renamed"), Path.Combine(saves, "replaced"), true);
        Directory.Move(Path.Combine(saves, "folder"), Path.Combine(saves, "moved"));
        Directory.Delete(Path.Combine(saves, "gone"));
        File.WriteAllText(Path.Combine(saves, "empty"), "");
        await storage.Reopen();
        Assert.That(Listing(saves), Is.EqualTo("appended empty moved moved/inner moved/inner/file overwritten replaced shortened untouched"));
        Assert.That(File.ReadAllText(Path.Combine(saves, "overwritten")), Is.EqualTo("after"));
        Assert.That(File.ReadAllText(Path.Combine(saves, "shortened")), Is.EqualTo("before"));
        Assert.That(File.ReadAllText(Path.Combine(saves, "appended")), Is.EqualTo("before, and longer, after"));
        Assert.That(File.ReadAllText(Path.Combine(saves, "moved", "inner", "file")), Is.EqualTo("moved along"));
        Assert.That(File.ReadAllText(Path.Combine(saves, "empty")), Is.Empty);
    }

    // Games sort their saves by when each was made.
    [Test]
    public async Task Dates_AreKept()
    {
        await using Opened storage = await Opened.Begin();
        string save = Path.Combine(Storage.SavesDirectory, "dated");
        File.WriteAllText(save, "x");
        DateTime date = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(save, date);
        await storage.Reopen();
        Assert.That(File.GetLastWriteTimeUtc(save), Is.EqualTo(date));
        string slot = Path.Combine(Storage.SavesDirectory, "slot");
        Directory.CreateDirectory(slot);
        Directory.SetLastWriteTimeUtc(slot, date);
        await storage.Reopen();
        Assert.That(Directory.GetLastWriteTimeUtc(slot), Is.EqualTo(date));
        // Dated by what changes in it, now and after a reload.
        File.WriteAllText(Path.Combine(slot, "new"), "x");
        DateTime changed = Directory.GetLastWriteTimeUtc(slot);
        Assert.That(changed, Is.GreaterThan(date));
        await storage.Reopen();
        Assert.That(Directory.GetLastWriteTimeUtc(slot), Is.EqualTo(changed));
    }

    // The renames that safe writing is made of, back to back, which copying a file at a time gets wrong.
    [Test]
    public async Task WrittenRepeatedly_KeepsTheLast()
    {
        await using Opened storage = await Opened.Begin();
        string save = Path.Combine(Storage.SavesDirectory, "again");
        for (int round = 0; round < 50; round++)
        {
            Storage.Write(save, System.Text.Encoding.UTF8.GetBytes($"round {round}"));
            if (round % 10 == 0)
            {
                await Task.Yield();
            }
        }
        await storage.Reopen();
        Assert.That(File.ReadAllText(save), Is.EqualTo("round 49"));
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("again"));
    }

    // What a page that dies partway leaves is the last whole file, whoever else reads the one being written.
    [Test]
    public async Task HeldOpen_IsStoredOnceClosed()
    {
        await using Opened storage = await Opened.Begin();
        string save = Path.Combine(Storage.SavesDirectory, "held");
        File.WriteAllText(save, "before");
        await Settled();
        using (FileStream file = new FileStream(save, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            file.Write("half"u8);
            file.Flush(true);
            using (FileStream reader = new FileStream(save, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                reader.ReadByte();
            }
            Assert.That(await Stored(storage.Id, "saves/held"), Is.EqualTo("before"));
            file.Write(" and whole"u8);
        }
        Assert.That(await Stored(storage.Id, "saves/held"), Is.EqualTo("half and whole"));
    }

    [Test]
    public async Task HeldOpen_WhereAFolderWas_IsStoredOnceClosed()
    {
        await using Opened storage = await Opened.Begin();
        string path = Path.Combine(Storage.SavesDirectory, "it");
        Storage.Write(Path.Combine(path, "inside"), "x"u8);
        await Settled();
        Directory.Delete(path, true);
        using (FileStream file = new FileStream(path, FileMode.CreateNew))
        {
            file.Write("half"u8);
            file.Flush(true);
            Assert.That(await Stored(storage.Id, "saves/it"), Is.Not.EqualTo("half"));
        }
        Assert.That(await Stored(storage.Id, "saves/it"), Is.EqualTo("half"));
    }

    // Neither name may be lost meanwhile.
    [Test]
    public async Task RenamedWhileOpen_MovesOnceClosed()
    {
        await using Opened storage = await Opened.Begin();
        string old = Path.Combine(Storage.SavesDirectory, "old");
        File.WriteAllText(old, "before");
        await Settled();
        using (FileStream file = new FileStream(old, FileMode.Append))
        {
            file.Write(", after"u8);
            file.Flush(true);
            File.Move(old, Path.Combine(Storage.SavesDirectory, "new"));
            Assert.That(await Stored(storage.Id, "saves/old"), Is.EqualTo("before"));
        }
        await storage.Reopen();
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("new"));
        Assert.That(File.ReadAllText(Path.Combine(Storage.SavesDirectory, "new")), Is.EqualTo("before, after"));
    }

    // One tab removes the folder that another then saves in, or makes a file of it: the game still starts, with all that can be read.
    [Test]
    public async Task OtherTab_CannotKeepTheGameFromStarting()
    {
        await using Opened storage = await Opened.Begin();
        string slot = Path.Combine(Storage.SavesDirectory, "slot", "file");
        Storage.Write(slot, "x"u8);
        Storage.Write(Path.Combine(Storage.SavesDirectory, "whole"), "y"u8);
        await Settled();
        await OtherRemoves(storage.Id, "saves/slot");
        await storage.Reopen();
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("slot slot/file whole"), "a folder with no record of its own is made anyway");
        await OtherStores(storage.Id, "saves/slot");
        await Open(storage.Id);
        Assert.That(TakeProblems(), Does.Contain("saves/slot/file"));
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("slot whole"));
        Assert.That(Storage.AreKept, Is.True);
        // And a save in a folder another tab removed brings the folder along.
        await OtherRemoves(storage.Id, "saves");
        Storage.Write(Path.Combine(Storage.SavesDirectory, "later"), "z"u8);
        await Settled();
        Assert.That(await Stored(storage.Id, "saves"), Is.EqualTo("a folder"));
    }

    // Whether they were written in one frame, as here, or later.
    [Test]
    public async Task OneFileRefused_LeavesTheOthersStored()
    {
        await using Opened storage = await Opened.Begin();
        RefuseFile("device/replay", int.MaxValue);
        string save = Path.Combine(Storage.SavesDirectory, "save");
        File.WriteAllText(Path.Combine(Storage.DeviceDirectory, "replay"), "too big");
        File.WriteAllText(save, "small");
        Assert.That(await Stored(storage.Id, "saves/save"), Is.EqualTo("small"));
        Assert.That(Storage.AreKept, Is.False);
        File.WriteAllText(save, "later");
        Assert.That(await Stored(storage.Id, "saves/save"), Is.EqualTo("later"));
        Assert.That(Storage.AreKept, Is.False);
        Assert.That(TakeProblems().Split('\n'), Has.Length.EqualTo(1), "told once, not at every save");
        RefuseFile("", 0);
        File.WriteAllText(save, "again");
        Assert.That(await Stored(storage.Id, "device/replay"), Is.EqualTo("too big"));
        Assert.That(Storage.AreKept, Is.True);
    }

    // As a log is, written in the same frame as a save that the browser refused once.
    [Test]
    public async Task FileHeldOpen_LeavesTheOthersStored()
    {
        await using Opened storage = await Opened.Begin();
        string save = Path.Combine(Storage.SavesDirectory, "save");
        string log = Path.Combine(Storage.SavesDirectory, "log");
        RefuseWriting(true);
        File.WriteAllText(log, "a");
        File.WriteAllText(save, "first");
        await Settled();
        RefuseWriting(false);
        using (FileStream held = new FileStream(log, FileMode.Append))
        {
            held.Write("b"u8);
            held.Flush(true);
            File.WriteAllText(save, "second");
            Assert.That(await Stored(storage.Id, "saves/save"), Is.EqualTo("second"));
        }
        Assert.That(await Stored(storage.Id, "saves/log"), Is.EqualTo("ab"));
        Assert.That(Storage.AreKept, Is.True);
    }

    // The old save must be under one name or the other at every moment, a refusal in the middle included.
    [Test]
    public async Task RotatedSave_KeepsTheOldOne()
    {
        await using Opened storage = await Opened.Begin();
        string save = Path.Combine(Storage.SavesDirectory, "save");
        string backup = Path.Combine(Storage.SavesDirectory, "backup");
        File.WriteAllText(save, "old");
        await Settled();
        RefuseFile("saves/backup", 1);
        File.Move(save, backup);
        // In a task of the page's own, while the rename is being stored.
        await Task.Yield();
        Storage.Write(save, "new"u8);
        Assert.That(await Stored(storage.Id, "saves/backup"), Is.EqualTo("old"));
        Assert.That(await Stored(storage.Id, "saves/save"), Is.EqualTo("new"));
        Assert.That(Storage.AreKept, Is.True, "a refusal that passed is made good without another change");
        Assert.That(TakeProblems(), Is.Empty);
    }

    [Test]
    public async Task RotatedFolder_KeepsTheOldFiles_WhileOneIsHeldOpen()
    {
        await using Opened storage = await Opened.Begin();
        string slot = Path.Combine(Storage.SavesDirectory, "slot");
        Storage.Write(Path.Combine(slot, "save"), "old"u8);
        File.WriteAllText(Path.Combine(slot, "log"), "a");
        await Settled();
        using (FileStream held = new FileStream(Path.Combine(slot, "log"), FileMode.Append))
        {
            held.Write("b"u8);
            held.Flush(true);
            Directory.Move(slot, Path.Combine(Storage.SavesDirectory, "backup"));
            Storage.Write(Path.Combine(slot, "save"), "new"u8);
            Assert.That(await Stored(storage.Id, "saves/backup/save"), Is.EqualTo("old"));
            Assert.That(await Stored(storage.Id, "saves/slot/save"), Is.EqualTo("new"));
            Assert.That(await Stored(storage.Id, "saves/slot/log"), Is.EqualTo("a"), "the open one keeps its old record meanwhile");
        }
        await storage.Reopen();
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("backup backup/log backup/save slot slot/save"));
        Assert.That(File.ReadAllText(Path.Combine(Storage.SavesDirectory, "backup", "log")), Is.EqualTo("ab"));
    }

    [Test]
    public async Task RenameThatFailsPartway_KeepsTheOldFile()
    {
        await using Opened storage = await Opened.Begin();
        string old = Path.Combine(Storage.SavesDirectory, "old");
        File.WriteAllText(old, "precious");
        await Settled();
        BreakFile("saves/new");
        File.Move(old, Path.Combine(Storage.SavesDirectory, "new"));
        Assert.That(await Stored(storage.Id, "saves/old"), Is.EqualTo("precious"));
        // Renamed once more, still refused: the old one stays until its newest name is stored.
        BreakFile("saves/newer");
        File.Move(Path.Combine(Storage.SavesDirectory, "new"), Path.Combine(Storage.SavesDirectory, "newer"));
        Assert.That(await Stored(storage.Id, "saves/old"), Is.EqualTo("precious"));
        BreakFile("");
        TakeProblems();
        File.WriteAllText(Path.Combine(Storage.SavesDirectory, "other"), "x");
        await storage.Reopen();
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("newer other"));
        Assert.That(File.ReadAllText(Path.Combine(Storage.SavesDirectory, "newer")), Is.EqualTo("precious"));
    }

    // The game saves as the page goes, which may be the last thing it does: every file must have been asked for by then, one whose last save is still on its way included.
    [Test]
    public async Task SavedAsThePageGoes_IsStored()
    {
        await using Opened storage = await Opened.Begin();
        string first = Path.Combine(Storage.SavesDirectory, "first");
        File.WriteAllText(first, "a");
        await Task.Yield();
        SetHidden(true);
        try
        {
            CountAsked(true);
            File.WriteAllText(first, "b");
            File.WriteAllText(Path.Combine(Storage.SavesDirectory, "second"), "c");
            // The microtasks that end this task of the page's, and nothing the browser has to say of it.
            await Microtask();
            Assert.That(CountAsked(false), Is.EqualTo("saves/first saves/second"));
        }
        finally
        {
            SetHidden(false);
        }
        await storage.Reopen();
        Assert.That(File.ReadAllText(first), Is.EqualTo("b"));
    }

    // Refused as the game renames it, and again as it is stored under its new name.
    [Test]
    public async Task RenamedWhileRefused_KeepsOneName()
    {
        await using Opened storage = await Opened.Begin();
        string save = Path.Combine(Storage.SavesDirectory, "save");
        File.WriteAllText(save, "old");
        await Settled();
        RefuseFile("saves/save", 1);
        File.WriteAllText(save, "new");
        await Task.Yield();
        RefuseFile("saves/backup", int.MaxValue);
        File.Move(save, Path.Combine(Storage.SavesDirectory, "backup"));
        Assert.That(await Stored(storage.Id, "saves/save"), Is.Not.EqualTo("nothing"));
        Assert.That(TakeProblems(), Is.Not.Empty);
        RefuseFile("", 0);
        File.WriteAllText(Path.Combine(Storage.SavesDirectory, "other"), "x");
        await storage.Reopen();
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("backup other"));
        Assert.That(File.ReadAllText(Path.Combine(Storage.SavesDirectory, "backup")), Is.EqualTo("new"));
    }

    // As when the player clears the site's data, which closes the connection too.
    [Test]
    public async Task DatabaseDeleted_IsStoredAnew()
    {
        await using Opened storage = await Opened.Begin();
        Storage.Write(Path.Combine(Storage.SavesDirectory, "slot", "early"), "x"u8);
        await Settled();
        await Remove(storage.Id);
        await Settled();
        Assert.That(Storage.AreKept, Is.True);
        Assert.That(await Stored(storage.Id, "saves/slot/early"), Is.EqualTo("x"));
        Storage.Write(Path.Combine(Storage.SavesDirectory, "late"), "y"u8);
        await storage.Reopen();
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("late slot slot/early"));
    }

    [Test]
    public async Task OtherGames_AreApart()
    {
        await using Opened storage = await Opened.Begin();
        File.WriteAllText(Path.Combine(Storage.SavesDirectory, "mine"), "x");
        await Settled();
        string other = storage.Id + "-dev";
        try
        {
            await Open(other);
            Assert.That(Listing("/storage"), Is.Empty);
        }
        finally
        {
            await Open(storage.Id);
            await Remove(other);
        }
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("mine"));
    }

    [Test]
    public async Task RefusedAtTheStart_StillWorksButSaysSo()
    {
        await using Opened storage = await Opened.Begin();
        RefuseOpening(true);
        await Open(storage.Id);
        Assert.That(TakeProblems(), Does.Contain("refused to open"));
        Assert.That(Storage.AreKept, Is.False);
        string save = Path.Combine(Storage.SavesDirectory, "save");
        Storage.Write(save, "x"u8);
        Assert.That(File.ReadAllText(save), Is.EqualTo("x"));
    }

    [Test]
    public async Task RefusedLater_SaysSoAndTriesAgain()
    {
        await using Opened storage = await Opened.Begin();
        string first = Path.Combine(Storage.SavesDirectory, "first");
        RefuseWriting(true);
        File.WriteAllText(first, "refused once");
        File.WriteAllText(Path.Combine(Storage.SavesDirectory, "second"), "refused too");
        await Settled();
        Assert.That(Storage.AreKept, Is.False);
        Assert.That(TakeProblems().Split('\n'), Has.Length.EqualTo(1), "told once, not at every write");
        RefuseWriting(false);
        File.WriteAllText(Path.Combine(Storage.SavesDirectory, "third"), "stored");
        await Settled();
        Assert.That(Storage.AreKept, Is.True);
        await storage.Reopen();
        Assert.That(Listing(Storage.SavesDirectory), Is.EqualTo("first second third"));
        Assert.That(File.ReadAllText(first), Is.EqualTo("refused once"));
    }

    // Any thread of a game may save, and ask whether it was kept.
    [Test]
    [RequiresMultithreading]
    public async Task FromAnotherThread_IsKept()
    {
        await using Opened storage = await Opened.Begin();
        string save = Path.Combine(Storage.SavesDirectory, "threaded");
        bool kept = await Task.Run(() =>
        {
            Storage.Write(save, "x"u8);
            return Storage.AreKept;
        });
        Assert.That(kept, Is.True);
        await storage.Reopen();
        Assert.That(File.ReadAllText(save), Is.EqualTo("x"));
    }
}
