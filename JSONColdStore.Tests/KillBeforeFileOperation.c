/*
 * Loaded into the test's child process with LD_PRELOAD (Linux). From the moment the file KS_ARM exists, it
 * numbers every rename, link, unlink, mkdir, rmdir, fsync and fdatasync on a path that contains KS_DIR, writes
 * one line per operation to KS_LOG, and kills the process with SIGKILL just before operation number KS_AT.
 * With KS_AT=0 it only counts.
 */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <limits.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <unistd.h>

static long counter = 0;

static const char *inside(const char *path, const char *dir)
{
    const char *found = strstr(path, dir);
    if (!found) return path;
    found += strlen(dir);
    while (*found == '/') found++;
    return *found ? found : ".";
}

static void hit(const char *operation, const char *path, const char *target)
{
    const char *dir = getenv("KS_DIR"), *arm = getenv("KS_ARM"), *log = getenv("KS_LOG"), *at = getenv("KS_AT");
    if (!dir || !arm || !log || !path) return;
    if (access(arm, F_OK) != 0) return;
    if (!strstr(path, dir)) return;

    long number = __atomic_add_fetch(&counter, 1, __ATOMIC_SEQ_CST);
    long kill_at = at ? atol(at) : 0;
    char line[PATH_MAX * 2 + 64];
    int length = target
        ? snprintf(line, sizeof line, "%ld %s %s -> %s\n", number, operation, inside(path, dir), inside(target, dir))
        : snprintf(line, sizeof line, "%ld %s %s\n", number, operation, inside(path, dir));

    int file = open(log, O_WRONLY | O_APPEND | O_CREAT, 0644);
    if (file >= 0)
    {
        if (write(file, line, (size_t)length) != length) _exit(70);
        close(file);
    }

    if (kill_at > 0 && number == kill_at) raise(SIGKILL);
}

static void hit_descriptor(const char *operation, int descriptor)
{
    char link_path[64], path[PATH_MAX];
    snprintf(link_path, sizeof link_path, "/proc/self/fd/%d", descriptor);
    ssize_t length = readlink(link_path, path, sizeof path - 1);
    if (length <= 0) return;
    path[length] = 0;
    hit(operation, path, NULL);
}

// The path of a name in an open folder, as the calls below are given it.
static const char *at_path(int folder, const char *name, char *path, size_t size)
{
    if (!name || name[0] == '/' || folder == AT_FDCWD) return name;
    char link_path[64], opened[PATH_MAX];
    snprintf(link_path, sizeof link_path, "/proc/self/fd/%d", folder);
    ssize_t length = readlink(link_path, opened, sizeof opened - 1);
    if (length <= 0) return name;
    opened[length] = 0;
    snprintf(path, size, "%s/%s", opened, name);
    return path;
}

#define NEXT(name) static __typeof__(&name) real; if (!real) real = (__typeof__(&name))dlsym(RTLD_NEXT, #name)

int rename(const char *from, const char *to) { NEXT(rename); hit("rename", from, to); return real(from, to); }
int link(const char *from, const char *to) { NEXT(link); hit("link", from, to); return real(from, to); }
int unlink(const char *path) { NEXT(unlink); hit("unlink", path, NULL); return real(path); }
int rmdir(const char *path) { NEXT(rmdir); hit("rmdir", path, NULL); return real(path); }
int mkdir(const char *path, mode_t mode) { NEXT(mkdir); hit("mkdir", path, NULL); return real(path, mode); }
int renameat(int from_folder, const char *from, int to_folder, const char *to)
{
    NEXT(renameat);
    char source[PATH_MAX * 2], destination[PATH_MAX * 2];
    hit("rename", at_path(from_folder, from, source, sizeof source), at_path(to_folder, to, destination, sizeof destination));
    return real(from_folder, from, to_folder, to);
}

int unlinkat(int folder, const char *name, int flags)
{
    NEXT(unlinkat);
    char path[PATH_MAX * 2];
    hit(flags & AT_REMOVEDIR ? "rmdir" : "unlink", at_path(folder, name, path, sizeof path), NULL);
    return real(folder, name, flags);
}

int mkdirat(int folder, const char *name, mode_t mode)
{
    NEXT(mkdirat);
    char path[PATH_MAX * 2];
    hit("mkdir", at_path(folder, name, path, sizeof path), NULL);
    return real(folder, name, mode);
}

int fsync(int descriptor) { NEXT(fsync); hit_descriptor("fsync", descriptor); return real(descriptor); }
int fdatasync(int descriptor) { NEXT(fdatasync); hit_descriptor("fdatasync", descriptor); return real(descriptor); }
