/* T-N (DESIGN-B r2 §7): glibc's struct statvfs layout on this host, for the C# allowance's fstatvfs P/Invoke.
   Compiled at test time with /usr/bin/cc. Usage: statvfs_layout <path>; prints "key value" lines. */
#include <fcntl.h>
#include <stddef.h>
#include <stdio.h>
#include <sys/statvfs.h>
#include <unistd.h>

int main(int argc, char **argv) {
    struct statvfs s;
    int fd;
    if (argc != 2) return 2;
    fd = open(argv[1], O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    if (fd < 0 || fstatvfs(fd, &s) != 0) return 1;
    printf("sizeof_statvfs %zu\n", sizeof(struct statvfs));
    printf("offsetof_f_flag %zu\n", offsetof(struct statvfs, f_flag));
    printf("sizeof_f_flag %zu\n", sizeof(s.f_flag));
    printf("ST_RDONLY %lu\n", (unsigned long)ST_RDONLY);
    printf("f_flag %lu\n", (unsigned long)s.f_flag);
    close(fd);
    return 0;
}
