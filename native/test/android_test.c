#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/auxv.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

int dp_install(const char *);
void dp_uninstall(void);
void dp_set_context(const unsigned char *, int);
void dp_set_main(void);
int dp_sample_main(char *, int);
long long dp_inode(const char *);
extern int dp_fault;
uintptr_t dp_strip(uintptr_t);

__attribute__((noinline)) void crash_c(void) { *(volatile int *)0 = 1; }
__attribute__((noinline)) void crash_b(void) { crash_c(); }
__attribute__((noinline)) void crash_a(void) { crash_b(); }

enum scenario {
    WALK, WORKER, ABORT_CASE, TRAP, PREVIOUS, CHAIN, REPLACE, LEAVE, RESTORE, FAULT, BAD_FP, BOTH,
    STACK_KEPT, STACK_ADDED, FORMAT, CONTEXT_MAX, CONTEXT_BIG, INSTALL_FAILS, INODE, NO_SAMPLER, PAC,
    REINSTALL, REINSTALL_ABORT, REINSTALL_RESTORED, COUNT
};
static const char *names[] = {
    "main-thread fault", "worker fault", "abort", "trap", "previous handler runs", "later handler chains",
    "later handler does not chain", "uninstall leaves a later handler", "uninstall restores the previous handler",
    "fault after the first write", "bad frame pointer", "two threads crash", "existing alt stack kept",
    "alt stack added only when missing", "record format", "context of 12 KiB", "context over 12 KiB",
    "failed install leaves nothing", "inode", "no sampler", "pac", "reinstall under a later handler",
    "reinstall under a later handler, abort", "reinstall after a later handler restored ours"};
_Static_assert(sizeof(names) / sizeof(*names) == COUNT, "one name per case");

static int marker;
static atomic_int hits, ready;
static struct sigaction saved;
static enum scenario scenario;
static char data[5 << 20];
static ssize_t size;
static unsigned char big[12 * 1024 + 1];
static unsigned char own_stack[128 * 1024];

static void previous(int sig) {
    write(marker, "x", 1);
    atomic_fetch_add(&hits, 1);
    if (scenario == BOTH) {
        while (atomic_load(&hits) < 2) {}
        // A direct delivery to the restored handler would retry the fault on return.
        // SIGSEGV is blocked on both threads until sigsuspend unmasks it.
        sigset_t empty;
        sigemptyset(&empty);
        signal(sig, SIG_DFL);
        kill(getpid(), sig);
        for (;;) sigsuspend(&empty);
    }
}

static void later(int sig, siginfo_t *info, void *uc) {
    if (scenario == CHAIN || scenario == REINSTALL || scenario == REINSTALL_ABORT) saved.sa_sigaction(sig, info, uc);
    else {
        signal(sig, SIG_DFL);
        raise(sig);
    }
}

static void *race(void *unused) {
    atomic_fetch_add(&ready, 1);
    while (atomic_load(&ready) < 2) {}
    crash_a();
    return unused;
}

static void *worker(void *unused) {
    crash_a();
    return unused;
}

static int same_handler(int sig, void (*fn)(int)) {
    struct sigaction current;
    return !sigaction(sig, NULL, &current) && current.sa_handler == fn;
}

static void child(void) {
    alarm(5);
    signal(SIGSEGV, previous);
    if (scenario == REINSTALL_ABORT) signal(SIGABRT, previous);
    if (scenario == INSTALL_FAILS) {
        stack_t before, after;
        struct sigaction abort_before;
        sigaltstack(NULL, &before);
        sigaction(SIGABRT, NULL, &abort_before);
        symlink("target", "link");
        int ok = !dp_install("missing/record") && !dp_install("link") && !dp_install(NULL) &&
                 access("target", F_OK) && same_handler(SIGSEGV, previous) &&
                 same_handler(SIGABRT, abort_before.sa_handler) &&
                 !sigaltstack(NULL, &after) && after.ss_sp == before.ss_sp && after.ss_flags == before.ss_flags;
        ok = ok && dp_install("record") && dp_install("record") && !same_handler(SIGSEGV, previous);
        dp_uninstall();
        _exit(!(ok && same_handler(SIGSEGV, previous)));
    }
    if (scenario == STACK_ADDED) {
        stack_t off = {.ss_flags = SS_DISABLE}, current;
        if (sigaltstack(&off, NULL) || !dp_install("record") || sigaltstack(NULL, &current) ||
            (current.ss_flags & SS_DISABLE) || current.ss_size != 64 * 1024) _exit(4);
        dp_uninstall();
        _exit(sigaltstack(NULL, &current) || !(current.ss_flags & SS_DISABLE));
    }
    if (scenario == STACK_KEPT) {
        stack_t mine = {.ss_sp = own_stack, .ss_size = sizeof(own_stack)}, current;
        if (sigaltstack(&mine, NULL) || !dp_install("record") || sigaltstack(NULL, &current) ||
            current.ss_sp != own_stack || current.ss_size != sizeof(own_stack)) _exit(4);
        crash_a();
    }
    if (!dp_install("record")) _exit(2);
    if (scenario == ABORT_CASE) abort();
    if (scenario == REINSTALL || scenario == REINSTALL_ABORT || scenario == REINSTALL_RESTORED) {
        // The later handler keeps ours as its previous one across the uninstall.
        int sig = scenario == REINSTALL_ABORT ? SIGABRT : SIGSEGV;
        struct sigaction action = {.sa_flags = SA_SIGINFO, .sa_sigaction = later};
        sigaction(sig, &action, &saved);
        dp_uninstall();
        if (scenario == REINSTALL_RESTORED) sigaction(sig, &saved, NULL);
        if (!dp_install("record")) _exit(2);
        if (sig == SIGABRT) abort();
    }
    if (scenario == TRAP) __builtin_trap();
    if (scenario == RESTORE) {
        dp_uninstall();
        _exit(!same_handler(SIGSEGV, previous));
    }
    if (scenario == CHAIN || scenario == REPLACE || scenario == LEAVE) {
        struct sigaction action = {.sa_flags = SA_SIGINFO, .sa_sigaction = later};
        sigaction(SIGSEGV, &action, &saved);
        if (scenario == LEAVE) {
            dp_uninstall();
            sigaction(SIGSEGV, NULL, &saved);
            _exit(saved.sa_sigaction != later);
        }
    }
    if (scenario == WORKER) {
        pthread_t other;
        pthread_create(&other, NULL, worker, NULL);
        pthread_join(other, NULL);
        _exit(3);
    }
    if (scenario == BOTH) {
        pthread_t other;
        pthread_create(&other, NULL, race, NULL);
        race(NULL);
    }
    if (scenario == FORMAT) {
        dp_set_context((const unsigned char *)"{\"first\":1}", 11);
        dp_set_context((const unsigned char *)"{\"k\":\"v\"}", 9);
    }
    if (scenario == CONTEXT_MAX || scenario == CONTEXT_BIG) {
        dp_set_context((const unsigned char *)"{\"k\":\"v\"}", 9);
        memset(big, 'x', sizeof(big));
        dp_set_context(big, scenario == CONTEXT_MAX ? 12 * 1024 : 12 * 1024 + 1);
    }
    if (scenario == FAULT) dp_fault = 1;
    if (scenario == BAD_FP) {
        // Put the bogus fp inside the walk window. Delivery uses the alternate stack.
        void *hole = mmap(NULL, 65536, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        if (hole == MAP_FAILED || munmap(hole, 65536)) _exit(4);
        __asm__ volatile("mov sp, %0\n add x29, sp, #16\n mov x9, #0\n str wzr, [x9]"
                         : : "r"(hole) : "x9", "memory");
        __builtin_unreachable();
    }
    crash_a();
    _exit(3);
}

// A pac-ret frame stores a signed return address; the compiler strips the builtin's copy.
__attribute__((noinline)) static int pac_frame(void) {
    uintptr_t stored = ((uintptr_t *)__builtin_frame_address(0))[1];
    uintptr_t expected = (uintptr_t)__builtin_return_address(0);
    return stored != expected && dp_strip(stored) == expected;
}

static int pac(void) {
    if (!(getauxval(AT_HWCAP) & HWCAP_PACA)) return -1;
    uintptr_t code = (uintptr_t)crash_a;
    register uintptr_t x17 __asm__("x17") = code, x16 __asm__("x16") = 42;
    __asm__("hint #8" : "+r"(x17) : "r"(x16)); // pacia1716
    uintptr_t high = code | 0x7full << 48 | 0xffull << 56;
    return x17 != code && dp_strip(x17) == code && dp_strip(high) == code && dp_strip(code) == code &&
           pac_frame();
}

static int mapped(uintptr_t address) {
    for (char *line = strstr(data, "\nmaps\n"); line && (line = strchr(line + 1, '\n')) &&
         strncmp(line + 1, "maps-end", 8);) {
        char *end;
        uintptr_t low = strtoul(line + 1, &end, 16), high = strtoul(end + 1, NULL, 16);
        if (low <= address && address < high) return 1;
    }
    return 0;
}

static int symbol(uintptr_t address, const char *name) {
    Dl_info info;
    return dladdr((void *)address, &info) && info.dli_sname && !strcmp(info.dli_sname, name);
}

static int hex(const char *p, const char *end) {
    if (p == end || end - p > 16) return 0;
    for (; p < end; p++)
        if (!(*p >= '0' && *p <= '9') && !(*p >= 'a' && *p <= 'f')) return 0;
    return 1;
}

static int digits(const char *p, const char *end) {
    if (p < end && *p == '-') p++;
    if (p == end) return 0;
    for (; p < end; p++)
        if (*p < '0' || *p > '9') return 0;
    return 1;
}

// The order and syntax AndroidRecord.cs reads. Returns the context length, or -1.
static long fields(pid_t pid, int sig, int *tid) {
    const char *keys[] = {"pid ", "tid ", "signal ", "code ", "fault 0x", "time ", "context "};
    long values[7];
    char *p = data + 19;
    for (int i = 0; i < 7; i++) {
        char *end = strchr(p, '\n');
        size_t key = strlen(keys[i]);
        if (!end || strncmp(p, keys[i], key)) return -1;
        if (i == 4 ? !hex(p + key, end) : !digits(p + key, end)) return -1;
        values[i] = i == 4 ? 0 : strtol(p + key, NULL, 10);
        p = end + 1;
    }
    if (values[0] != pid || values[1] <= 0 || values[2] != sig || values[6] < 0 || values[6] > 12 * 1024) return -1;
    if (labs(values[5] / 1000 - (long)time(NULL)) > 60) return -1;
    p += values[6];
    if (*p++ != '\n') return -1;
    int frames = 0;
    for (char *end; strncmp(p, "frames-end\n", 11); p = end + 1, frames++) {
        end = strchr(p, '\n');
        if (!end || strncmp(p, "frame 0x", 8) || !hex(p + 8, end)) return -1;
    }
    if (!frames || frames > 100) return -1;
    *tid = values[1];
    return values[6];
}

static int test(enum scenario which) {
    if (which == PAC) return pac();
    if (which == NO_SAMPLER) {
        char out[64];
        dp_set_main();
        return dp_sample_main(out, sizeof(out)) == 0;
    }
    if (which == INODE) {
        struct stat info;
        int file = open("inode", O_WRONLY | O_CREAT | O_TRUNC, 0600);
        close(file);
        int ok = !stat("inode", &info) && dp_inode("inode") == (long long)info.st_ino && info.st_ino > 0 &&
                 dp_inode("missing") == -1 && dp_inode(NULL) == -1;
        unlink("inode");
        return ok;
    }
    scenario = which;
    size = 0;
    unlink("record");
    marker = open("marker", O_RDWR | O_CREAT | O_TRUNC, 0600);
    pid_t pid = fork();
    if (!pid) child();
    int status;
    if (pid < 0 || waitpid(pid, &status, 0) != pid) return 0;
    int count = lseek(marker, 0, SEEK_END);
    close(marker);
    unlink("link");
    struct stat info;
    int empty = !stat("record", &info) && info.st_size == 0;
    if (which == INSTALL_FAILS || which == STACK_ADDED) return WIFEXITED(status) && !WEXITSTATUS(status);
    if (which == RESTORE || which == LEAVE) return WIFEXITED(status) && !WEXITSTATUS(status) && empty;
    int sig = which == ABORT_CASE || which == REINSTALL_ABORT ? SIGABRT : which == TRAP ? SIGTRAP : SIGSEGV;
    if (!WIFSIGNALED(status) || WTERMSIG(status) != sig) return 0;
    if (which == REPLACE) return empty && count == 0;
    int fd = open("record", O_RDONLY);
    ssize_t n = read(fd, data, sizeof(data) - 1);
    close(fd);
    if (n <= 0) return 0;
    data[n] = 0;
    size = n;
    if (strncmp(data, "duckpanel-native 1\npid ", 23) || strstr(data + 1, "duckpanel-native")) return 0;
    // The first write ends after the context; a fault in the walk keeps the signal.
    if (which == FAULT)
        return n > 12 && !strcmp(data + n - 12, "\ncontext 0\n\n") && !strstr(data, "\nframe");
    int tid;
    long context = fields(pid, sig, &tid);
    if (context < 0) return 0;
    // The record before the maps names nothing by path.
    char *maps = strstr(data, "\nframes-end\nmaps\n");
    if (!maps || strncmp(data + n - 9, "maps-end\n", 9) || memchr(data, '/', maps - data)) return 0;
    if (which == BOTH) return count == 2;
    if (which == ABORT_CASE || which == TRAP) return count == 0 && tid == pid;
    if (count != 1) return 0;
    if (which == WORKER) return tid != pid && symbol(strtoul(strstr(data, "\nframe ") + 7, NULL, 16), "crash_c");
    if (which == BAD_FP) {
        char *first = strstr(data, "\nframe ");
        char *second = first ? strstr(first + 1, "\nframe ") : NULL;
        return first && (!second || !strstr(second + 1, "\nframe "));
    }
    if (which == FORMAT)
        return context == 9 && strstr(data, "\ncontext 9\n{\"k\":\"v\"}\nframe 0x") &&
               strstr(data, "\ncode 1\nfault 0x0\n") && tid == pid;
    if (which == CONTEXT_MAX) {
        char *bytes = strstr(data, "\ncontext 12288\n");
        return context == 12 * 1024 && bytes && strspn(bytes + 15, "x") == 12 * 1024 && bytes[15 + 12 * 1024] == '\n';
    }
    if (which == CONTEXT_BIG) return context == 0 && strstr(data, "\ncontext 0\n\nframe 0x");
    if (which != WALK) return 1;
    const char *expected[] = {"crash_c", "crash_b", "crash_a"};
    char *line = data;
    for (int i = 0; i < 3; i++) {
        line = strstr(line, "\nframe ");
        if (!line || !symbol(strtoul(line += 7, NULL, 16), expected[i])) return 0;
    }
    for (line = data; (line = strstr(line, "\nframe "));)
        if (!mapped(strtoul(line += 7, NULL, 16))) return 0;
    return tid == pid;
}

// The start of the record, control characters escaped, so a device failure can be read.
static void dump(void) {
    printf("  record (%zd bytes): ", size);
    for (ssize_t i = 0; i < size && i < 400; i++) {
        unsigned char c = data[i];
        if (c == '\n') printf("\\n");
        else if (c == '\\') printf("\\\\");
        else if (c < ' ' || c > '~') printf("\\x%02x", c);
        else putchar(c);
    }
    putchar('\n');
}

int main(void) {
    int failed = 0;
    for (int i = 0; i < COUNT; i++) {
        int ok = test(i);
        if (ok < 0) printf("SKIP %s (no pointer authentication)\n", names[i]);
        else printf("%s %s\n", ok ? "PASS" : "FAIL", names[i]);
        if (!ok) dump();
        fflush(stdout);
        failed |= !ok;
    }
    unlink("marker");
    unlink("record");
    unlink("target");
    return failed;
}
