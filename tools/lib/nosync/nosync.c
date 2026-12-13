// The no-sync shim the browser drivers preload into every browser they start on Linux (tools/lib/nosync.py): a browser's only files are a profile thrown away when it closes, so its syncs return at once rather than wait on a busy disk. libeatmydata's idea, written afresh and kept to the calls that flush a file's data, the ones a browser's profile makes (an strace of a start through it shows no sync and no O_SYNC open reaching the kernel). See ARCHITECTURE.md "Browser starts".
#define _GNU_SOURCE
#define _LARGEFILE64_SOURCE
#include <fcntl.h>
#include <sys/mman.h>
#include <unistd.h>

int fsync(int fd)
{
    (void)fd;
    return 0;
}

int fdatasync(int fd)
{
    (void)fd;
    return 0;
}

int syncfs(int fd)
{
    (void)fd;
    return 0;
}

void sync(void)
{
}

int sync_file_range(int fd, off64_t offset, off64_t nbytes, unsigned int flags)
{
    (void)fd;
    (void)offset;
    (void)nbytes;
    (void)flags;
    return 0;
}

int msync(void *addr, size_t length, int flags)
{
    (void)addr;
    (void)length;
    (void)flags;
    return 0;
}
