// What a game stores on the web (Buckminster.Storage's saves and device folders): files in emscripten's memory, which the page loads from an IndexedDB database before the project starts and writes back as they change. File calls run on the page's thread in every build, forwarded there by a threaded one, so this keeps no state in a worker.
//
// A path that changed is stored as it stands when it is sent, not as each change left it: a file with its bytes and the folders it is in, so none is ever stored without them, or its absence. A file changed by being written to counts as changed once nothing has it open.
//
// Each goes in a transaction of its own, at the end of the page's task it changed in, so that one the browser refuses leaves the rest alone, and a page that closes has asked for all it could. Only a renamed file's old and new path go together: otherwise it could be deleted under the one and not stored under the other. For the same reason a path waits while a transaction with it is on its way, since that could fail once a later one went through, as when a save is renamed to a backup and a new one written; but not once the page is hidden, when there may be no later. What is refused goes again at once, in case that passed, and then after the game's next change.
//
// Pinned emscripten internals (docs/wasm-toolchain.md checklist): the operations MEMFS gives each kind of node (its ops_table), which this wraps, and a node's `contents` and `usedBytes`.

addToLibrary({
  $BuckminsterStorage__deps: ['$FS', '$MEMFS'],
  $BuckminsterStorage__postset: 'BuckminsterStorage.install();',
  $BuckminsterStorage: {
    ROOT: '/storage',
    // The database's name, version, store and records are what players' browsers hold: a record's key is the path below ROOT, and its value { modified: milliseconds, contents: a Uint8Array, absent for a folder }.
    DATABASE_PREFIX: 'buckminster.',
    DATABASE_VERSION: 1,
    STORE: 'files',

    // The storage as it was last opened.
    session: null,
    // What to tell the engine's log, which takes them with the page's events (host.js takeEvents).
    problems: [],
    operations: null,

    install() {
#if PTHREADS
      if (ENVIRONMENT_IS_PTHREAD) {
        return;
      }
#endif
      globalThis.buckminsterStorage = {
        open: (id) => BuckminsterStorage.open(id),
        takeProblems: () => BuckminsterStorage.problems.splice(0),
        // For the engine's tests: once every change so far has been stored or refused.
        settled: async () => {
          const session = BuckminsterStorage.session;
          do {
            await new Promise((resolve) => setTimeout(resolve, 0));
          } while (session.scheduled || session.connecting || session.sent.length > 0);
        },
      };
      globalThis.document?.addEventListener('visibilitychange', () => {
        if (BuckminsterStorage.session !== null) {
          BuckminsterStorage.send(BuckminsterStorage.session);
        }
      });
    },

    // Mounts the storage with what the browser holds for `id`. A browser that won't give it still gets a mounted, empty one, whose files last as long as the page.
    async open(id) {
      if (BuckminsterStorage.session !== null) {
        // Opened before, as only the engine's tests do, to see what the browser kept.
        FS.unmount(BuckminsterStorage.ROOT);
        BuckminsterStorage.disconnect(BuckminsterStorage.session);
      } else {
        FS.mkdir(BuckminsterStorage.ROOT);
      }
      const session = BuckminsterStorage.session = {
        name: BuckminsterStorage.DATABASE_PREFIX + id,
        // Null while there is no connection to it.
        database: null,
        // Whether the files are those the browser held. Without them nothing may be stored: it would replace the player's saves with those of a game that found none.
        loaded: false,
        connecting: false,
        // What is to be stored, as groups of paths that go together: { paths: a Set, due: whether to send it as soon as it can go, refused: whether the browser wouldn't store it, retried: whether it had its second try since the last change }. No path is in two waiting groups. Sent are those on their way.
        waiting: [],
        sent: [],
        // Whether a task's changes are about to be sent.
        scheduled: false,
        // Whether the log was told that something isn't stored, once until everything is.
        told: false,
      };
      FS.mount(BuckminsterStorage, {}, BuckminsterStorage.ROOT);
      try {
        await BuckminsterStorage.connect(session);
        BuckminsterStorage.load(await BuckminsterStorage.readAll(session));
        session.loaded = true;
      } catch (error) {
        BuckminsterStorage.disconnect(session);
        BuckminsterStorage.problems.push(`this browser won't store what the game saves, so it lasts only until the page closes: ${BuckminsterStorage.describe(error)}`);
      }
    },

    // One record that can't be a file, such as one below what another tab made a file, costs only itself, and stays in the database.
    load(records) {
      const made = [];
      // Sorted by key, so a folder comes before what is in it.
      for (const [key, record] of records) {
        const path = `${BuckminsterStorage.ROOT}/${key}`;
        try {
          if (record.contents === undefined) {
            FS.mkdirTree(path);
          } else {
            FS.mkdirTree(path.slice(0, path.lastIndexOf('/')));
            FS.writeFile(path, record.contents, { canOwn: true });
          }
          made.push([path, record.modified]);
        } catch (error) {
          BuckminsterStorage.problems.push(`${key}, which the game saved, can't be read back: ${BuckminsterStorage.describe(error)}`);
        }
      }
      // Afterwards, since writing in a folder dates it.
      for (const [path, modified] of made) {
        FS.utime(path, modified, modified);
      }
    },

    connect(session) {
      return new Promise((resolve, reject) => {
        const request = indexedDB.open(session.name, BuckminsterStorage.DATABASE_VERSION);
        request.onupgradeneeded = () => request.result.createObjectStore(BuckminsterStorage.STORE);
        request.onerror = () => reject(request.error);
        request.onsuccess = () => {
          const database = session.database = request.result;
          const lost = () => {
            database.close();
            if (session.database === database) {
              session.database = null;
              BuckminsterStorage.reconnect(session);
            }
          };
          // Another tab needs the database to itself, for a newer version of the game or to delete it.
          database.onversionchange = lost;
          // The browser closed it: the player cleared the site's data, or a phone let go of it while the page was hidden.
          database.onclose = lost;
          resolve();
        };
      });
    },

    disconnect(session) {
      session.database?.close();
      session.database = null;
    },

    // Connects again after the connection was lost, and sends what waits.
    async reconnect(session) {
      if (session.connecting || session !== BuckminsterStorage.session || !session.loaded) {
        return;
      }
      session.connecting = true;
      try {
        await BuckminsterStorage.connect(session);
        if ((await BuckminsterStorage.readAll(session)).length === 0) {
          // It was deleted, so everything goes again, rather than leave the player the few files that change from here on.
          BuckminsterStorage.pathsUnder(FS.lookupPath(BuckminsterStorage.ROOT).node, '').filter((path) => path !== '' && !BuckminsterStorage.isPartial(path)).forEach((path) => BuckminsterStorage.wait(session, { paths: new Set([path]), due: true, refused: false, retried: false }));
        }
      } catch (error) {
        // The next change tries again.
        BuckminsterStorage.disconnect(session);
        session.waiting.forEach((group) => { group.due = false; group.refused = true; });
        BuckminsterStorage.tell(session, error);
      }
      session.connecting = false;
      if (session.database !== null) {
        session.waiting.forEach((group) => { group.due = true; });
        BuckminsterStorage.send(session);
      }
    },

    tell(session, error) {
      if (!session.told) {
        session.told = true;
        BuckminsterStorage.problems.push(`this browser failed to store what the game saved, which is lost if the page closes before a later save goes through: ${BuckminsterStorage.describe(error)}`);
      }
    },

    readAll(session) {
      return new Promise((resolve, reject) => {
        const transaction = session.database.transaction(BuckminsterStorage.STORE, 'readonly');
        const store = transaction.objectStore(BuckminsterStorage.STORE);
        const keys = store.getAllKeys();
        const values = store.getAll();
        transaction.oncomplete = () => resolve(keys.result.map((key, index) => [key, values.result[index]]));
        transaction.onabort = () => reject(transaction.error);
      });
    },

    // emscripten's own errors aren't Errors, and say nothing as text.
    describe: (error) => error instanceof FS.ErrnoError ? `file error ${error.errno}` : String(error),

    // emscripten's hook for a filesystem type.
    mount(mount) {
      return BuckminsterStorage.adopt(MEMFS.mount(mount));
    },

    // Gives a node of the storage operations that note what they change.
    adopt(node) {
      const operations = BuckminsterStorage.operations ??= BuckminsterStorage.wrap();
      if (FS.isDir(node.mode)) {
        node.node_ops = operations.folder;
      } else if (FS.isFile(node.mode)) {
        node.node_ops = operations.file;
        node.stream_ops = operations.stream;
        node.streams = 0;
        // Whether it was written to since it was last closed by all.
        node.unstored = false;
      }
      return node;
    },

    wrap() {
      const { dir, file } = MEMFS.ops_table;
      return {
        folder: {
          ...dir.node,
          setattr(node, attributes) {
            dir.node.setattr(node, attributes);
            if (attributes.mtime != null && !FS.isRoot(node)) {
              BuckminsterStorage.change(BuckminsterStorage.pathOf(node));
            }
          },
          mknod(parent, name, mode, dev) {
            const node = BuckminsterStorage.adopt(dir.node.mknod(parent, name, mode, dev));
            if (FS.isDir(node.mode)) {
              BuckminsterStorage.change(BuckminsterStorage.pathOf(node));
            } else {
              // Its maker has it open, and stores it by closing it.
              node.unstored = true;
            }
            return node;
          },
          rename(node, folder, name) {
            const before = BuckminsterStorage.pathsUnder(node, BuckminsterStorage.pathOf(node));
            dir.node.rename(node, folder, name);
            const after = BuckminsterStorage.pathsUnder(node, BuckminsterStorage.pathIn(folder, name));
            before.forEach((path, index) => BuckminsterStorage.change(path, after[index]));
          },
          unlink(parent, name) {
            dir.node.unlink(parent, name);
            BuckminsterStorage.change(BuckminsterStorage.pathIn(parent, name));
          },
          rmdir(parent, name) {
            dir.node.rmdir(parent, name);
            BuckminsterStorage.change(BuckminsterStorage.pathIn(parent, name));
          },
          symlink() {
            // Which a record can't hold.
            throw new FS.ErrnoError({{{ cDefs.EPERM }}});
          },
        },
        file: {
          ...file.node,
          setattr(node, attributes) {
            file.node.setattr(node, attributes);
            // Opening a file to replace it empties it first, so a new size waits for the file to be closed; a date set on a closed file doesn't.
            if (node.streams > 0 || attributes.size !== undefined) {
              node.unstored = true;
            } else if (attributes.mtime != null) {
              BuckminsterStorage.change(BuckminsterStorage.pathOf(node));
            }
          },
        },
        stream: {
          ...file.stream,
          open(stream) {
            stream.node.streams += 1;
          },
          dup(stream) {
            stream.node.streams += 1;
          },
          close(stream) {
            const node = stream.node;
            node.streams -= 1;
            if (node.streams > 0 || !node.unstored) {
              return;
            }
            node.unstored = false;
            // One removed while it was open has no path to store.
            if (node.parent.contents[node.name] === node) {
              BuckminsterStorage.change(BuckminsterStorage.pathOf(node));
            }
          },
          write(stream, ...rest) {
            stream.node.unstored = true;
            return file.stream.write(stream, ...rest);
          },
          msync(stream, ...rest) {
            stream.node.unstored = true;
            return file.stream.msync(stream, ...rest);
          },
        },
      };
    },

    // Paths are those below ROOT, whose own node is its own parent.
    pathIn(folder, name) {
      return FS.isRoot(folder) ? name : `${BuckminsterStorage.pathOf(folder)}/${name}`;
    },

    pathOf: (node) => BuckminsterStorage.pathIn(node.parent, node.name),

    // `node`'s own, which is `path`, and those of everything in it.
    pathsUnder(node, path) {
      if (!FS.isDir(node.mode)) {
        return [path];
      }
      return [path, ...Object.values(node.contents).flatMap((child) => BuckminsterStorage.pathsUnder(child, path === '' ? child.name : `${path}/${child.name}`))];
    },

    // A file being replaced, which Storage.Write renames over the old one once it is complete (src/core/cs/Storage.cs): never stored itself.
    isPartial: (path) => path.endsWith('.buckminster-partial'),

    // Notes that what is at these paths changed: one, or a renamed file's old and new.
    change(...paths) {
      const session = BuckminsterStorage.session;
      const kept = paths.filter((path) => !BuckminsterStorage.isPartial(path));
      if (!session.loaded || kept.length === 0) {
        return;
      }
      BuckminsterStorage.wait(session, { paths: new Set(kept), due: true, refused: false, retried: false });
      if (!session.scheduled) {
        session.scheduled = true;
        queueMicrotask(() => {
          session.scheduled = false;
          // What was refused goes again too.
          session.waiting.forEach((group) => { group.due = true; group.retried = false; });
          BuckminsterStorage.send(session);
        });
      }
    },

    // Has a group wait to be sent, joined with every one that waits and has a path of it.
    wait(session, group) {
      const joined = [group, ...session.waiting.filter((other) => !other.paths.isDisjointFrom(group.paths))];
      session.waiting = session.waiting.filter((other) => !joined.includes(other));
      session.waiting.push({
        paths: joined.reduce((union, other) => union.union(other.paths), new Set()),
        due: joined.some((other) => other.due),
        refused: joined.some((other) => other.refused),
        retried: joined.every((other) => other.retried),
      });
    },

    // Sends every group that is due and can go.
    send(session) {
      // Opened again since, its files are another session's.
      if (session !== BuckminsterStorage.session || session.connecting) {
        return;
      }
      if (session.database === null) {
        BuckminsterStorage.reconnect(session);
        return;
      }
      const hidden = globalThis.document?.visibilityState === 'hidden';
      for (const group of session.waiting.filter((each) => each.due)) {
        const onItsWay = session.sent.some((other) => !other.paths.isDisjointFrom(group.paths));
        if ((onItsWay && !hidden) || BuckminsterStorage.isHalfWritten(group)) {
          continue;
        }
        session.waiting = session.waiting.filter((other) => other !== group);
        session.sent.push(group);
        BuckminsterStorage.write(session, group).then(() => null, (error) => error ?? 'it gave no reason').then((error) => BuckminsterStorage.settle(session, group, error));
      }
    },

    // Takes a group's outcome: why the browser refused it, or null.
    settle(session, group, error) {
      session.sent = session.sent.filter((other) => other !== group);
      if (error !== null) {
        if (error.name === 'InvalidStateError') {
          // How a connection that closed without a word shows.
          BuckminsterStorage.disconnect(session);
        }
        if (group.retried) {
          BuckminsterStorage.tell(session, error);
        }
        BuckminsterStorage.wait(session, { paths: group.paths, due: !group.retried, refused: true, retried: true });
      } else if (![...session.waiting, ...session.sent].some((other) => other.refused)) {
        session.told = false;
      }
      BuckminsterStorage.send(session);
    },

    // Whether a file of the group is open and was written to, in which case the group waits for it to be closed, which is a change. Renamed since it was opened, or refused before.
    isHalfWritten: (group) => [...group.paths].some((path) => {
      const node = BuckminsterStorage.nodesOf(path)?.at(-1);
      return node !== undefined && FS.isFile(node.mode) && node.streams > 0 && node.unstored;
    }),

    // Asks the browser to store a group, whole or not at all, before it returns the promise of that.
    async write(session, { paths }) {
      // Read whole before anything is asked of the database.
      const files = new Map();
      const removed = [];
      for (const path of paths) {
        const nodes = BuckminsterStorage.nodesOf(path);
        if (nodes === null) {
          removed.push(path);
        }
        // Its folders too, each dated by what changed in it: for one that is gone, those that are still there, where there may be a file by now, which is stored for itself.
        (nodes ?? BuckminsterStorage.nodesOf(path.slice(0, Math.max(path.lastIndexOf('/'), 0)))?.filter((node) => FS.isDir(node.mode)))?.forEach((node) => files.set(BuckminsterStorage.pathOf(node), node));
      }
      const records = [...files].map(([path, node]) => [path, {
        modified: Number(node.mtime),
        // A copy, since a record takes a view's whole buffer, which has room to grow in.
        ...(FS.isDir(node.mode) ? {} : { contents: MEMFS.getFileDataAsTypedArray(node).slice() }),
      }]);
      await new Promise((resolve, reject) => {
        // Not with strict durability, which has the browser write each to the disk before the next: a page that closes loses those still behind others, all but the first or so in Chrome. The price is the last moments before the power fails.
        const transaction = session.database.transaction(BuckminsterStorage.STORE, 'readwrite', { durability: 'relaxed' });
        transaction.oncomplete = resolve;
        transaction.onabort = () => reject(transaction.error);
        try {
          const store = transaction.objectStore(BuckminsterStorage.STORE);
          removed.forEach((path) => store.delete(path));
          records.forEach(([path, record]) => store.put(record, path));
        } catch (error) {
          transaction.abort();
          reject(error);
          return;
        }
        // Rather than when the browser next gets round to it, which a closing page may not live to see.
        transaction.commit();
      });
    },

    // The nodes on the way to `path`, its own last, or null when there is no such file.
    nodesOf(path) {
      const nodes = [];
      let node = FS.lookupPath(BuckminsterStorage.ROOT).node;
      for (const name of path.split('/')) {
        if (!FS.isDir(node.mode) || !Object.hasOwn(node.contents, name)) {
          return null;
        }
        node = node.contents[name];
        nodes.push(node);
      }
      return nodes;
    },
  },

  // Whether the browser has refused nothing that isn't stored since, for Storage.AreKept: what is still on its way to it counts as stored. Not without a connection, when everything may have been deleted.
  buckminster_storage_kept__sig: 'i',
  buckminster_storage_kept__proxy: 'sync',
  buckminster_storage_kept__deps: ['$BuckminsterStorage'],
  buckminster_storage_kept: () => {
    const session = BuckminsterStorage.session;
    return session !== null && session.loaded && session.database !== null && ![...session.waiting, ...session.sent].some((group) => group.refused) ? 1 : 0;
  },
});
extraLibraryFuncs.push('$BuckminsterStorage');
