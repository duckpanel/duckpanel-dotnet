#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <linux/futex.h>
#include <pthread.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/auxv.h>
#include <sys/mman.h>
#include <sys/ptrace.h>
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
extern int (*dp_sampling)(int);
extern _Atomic int dp_served;
uintptr_t dp_strip(uintptr_t);

__attribute__((noinline)) void crash_c(void) { *(volatile int *)0 = 1; }
__attribute__((noinline)) void crash_b(void) { crash_c(); }
__attribute__((noinline)) void crash_a(void) { crash_b(); }

enum scenario {
    WALK, WORKER, ABORT_CASE, TRAP, PREVIOUS, CHAIN, REPLACE, LEAVE, RESTORE, FAULT, BAD_FP, BOTH,
    STACK_KEPT, STACK_ADDED, FORMAT, CONTEXT_MAX, CONTEXT_BIG, INSTALL_FAILS, INODE, PAC,
    REINSTALL, REINSTALL_ABORT, REINSTALL_RESTORED, DEEP, SAMPLE_SPIN, SAMPLE_BLOCKED, SAMPLE_FOREIGN_BEFORE,
    SAMPLE_FOREIGN_AFTER, SAMPLE_RESTORE, SAMPLE_UNSOLICITED, SAMPLE_STRESS, SAMPLE_NO_MAIN, SAMPLE_TRACED,
    SAMPLE_SMALL, SAMPLE_DEEP, SAMPLE_NESTED, SAMPLE_TIMEOUT, COUNT
};
static const char *names[] = {
    "main-thread fault", "worker fault", "abort", "trap", "previous handler runs", "later handler chains",
    "later handler does not chain", "uninstall leaves a later handler", "uninstall restores the previous handler",
    "fault after the first write", "bad frame pointer", "two threads crash", "existing alt stack kept",
    "alt stack added only when missing", "record format", "context of 12 KiB", "context over 12 KiB",
    "failed install leaves nothing", "inode", "pac", "reinstall under a later handler",
    "reinstall under a later handler, abort", "reinstall after a later handler restored ours",
    "deep recursion keeps 100 frames",
    "sample a spinning thread", "sample a blocked thread", "sample under an earlier SIGURG handler",
    "sample after a later SIGURG handler", "uninstall restores the SIGURG action", "unsolicited SIGURG",
    "200 samples at 5 ms", "sample without a main thread or from it", "sample while traced",
    "sample larger than the buffer", "sample of a deep recursion keeps 100 frames",
    "second sampler while one runs", "sample times out on a blocked SIGURG"};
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

static atomic_int deep_sink;

__attribute__((noinline)) void deep(int n, void (*leaf)(void)) {
    if (n) deep(n - 1, leaf);
    else leaf();
    atomic_fetch_add(&deep_sink, 1);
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
    if (scenario == DEEP) deep(150, crash_a);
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
static int frame_count;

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
    frame_count = frames;
    *tid = values[1];
    return values[6];
}


// ---- Main-thread sampler. Each case runs in a child; the "main" thread is a worker so the
// sampling (watchdog) thread differs from it, as in Unity.
static atomic_int target, stop_target, foreign_hits, blocked_word, blocked_result = 1, eintr_count;
static atomic_long slept_ms = -1;
static char sample[1 << 20];

// Things the sampled thread does to itself on request, from inside spin_c.
enum { UNBLOCK = 1, KILL, FORGE };
static atomic_int action, acted;
static long forge_result = -1;

__attribute__((noinline)) static void act(int what) {
    if (what == UNBLOCK) {
        sigset_t set;
        sigemptyset(&set);
        sigaddset(&set, SIGURG);
        pthread_sigmask(SIG_UNBLOCK, &set, NULL);
    } else if (what == KILL) {
        // Process-directed; the sampler blocks SIGURG while it asks, so only this thread takes it.
        kill(getpid(), SIGURG);
    } else if (what == FORGE) {
        // SI_TKILL with another sender's pid. The kernel allows that only to the caller's own thread.
        siginfo_t info;
        memset(&info, 0, sizeof(info));
        info.si_signo = SIGURG;
        info.si_code = SI_TKILL;
        info.si_pid = getpid() + 1;
        info.si_uid = getuid();
        forge_result = syscall(SYS_rt_tgsigqueueinfo, getpid(), syscall(SYS_gettid), SIGURG, &info);
    }
}

__attribute__((noinline)) void spin_c(void) {
    while (!atomic_load(&stop_target)) {
        int what = atomic_load(&action);
        if (what && !atomic_load(&acted)) {
            act(what);
            atomic_store(&acted, 1);
        }
    }
}

// Runs an action on the sampled thread and waits until it returned (and any signal it raised
// was handled there).
static void ask(int what) {
    atomic_store(&acted, 0);
    atomic_store(&action, what);
    while (!atomic_load(&acted)) usleep(100);
    atomic_store(&action, 0);
}
__attribute__((noinline)) void spin_b(void) { spin_c(); }
__attribute__((noinline)) void spin_a(void) { spin_b(); }

static void *spinner(void *unused) {
    dp_set_main();
    atomic_store(&target, (int)syscall(SYS_gettid));
    spin_a();
    return unused;
}

static void *masked_spinner(void *unused) {
    sigset_t set;
    sigemptyset(&set);
    sigaddset(&set, SIGURG);
    pthread_sigmask(SIG_BLOCK, &set, NULL);
    return spinner(unused);
}

static void *deep_spinner(void *unused) {
    dp_set_main();
    atomic_store(&target, (int)syscall(SYS_gettid));
    deep(150, spin_a);
    return unused;
}

// dp_sampling: stage 0 runs with a request pending, before the signal; nonzero skips the
// signal. Stage 1 runs after the handler finished, before the frames are copied.
static atomic_int hook_mode, nested_result = -1;
enum { HOOK_NONE, HOOK_KILL, HOOK_OTHER_THREAD, HOOK_FORGE, HOOK_NESTED };
static char nested[1 << 16];

static int hook(int stage) {
    int mode = atomic_load(&hook_mode);
    if (stage == 1) {
        // Once: a nested call that got through would come back here.
        if (mode == HOOK_NESTED && atomic_exchange(&hook_mode, HOOK_NONE) == HOOK_NESTED)
            atomic_store(&nested_result, dp_sample_main(nested, sizeof(nested)));
        return 0;
    }
    if (mode == HOOK_KILL) {
        // The kernel offers a process-directed signal to the thread-group leader first: this one.
        sigset_t set, old;
        sigemptyset(&set);
        sigaddset(&set, SIGURG);
        pthread_sigmask(SIG_BLOCK, &set, &old);
        ask(KILL);
        pthread_sigmask(SIG_SETMASK, &old, NULL);
    }
    else if (mode == HOOK_FORGE) ask(FORGE);
    else if (mode == HOOK_OTHER_THREAD) syscall(SYS_tgkill, getpid(), syscall(SYS_gettid), SIGURG);
    else return 0;
    return 1;
}

static long now_ms(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return t.tv_sec * 1000L + t.tv_nsec / 1000000;
}

__attribute__((noinline)) void block_futex(void) {
    long r = syscall(SYS_futex, &blocked_word, FUTEX_WAIT_PRIVATE, 0, NULL, NULL, 0);
    atomic_store(&blocked_result, r == 0 ? 0 : errno == EINTR ? -2 : r < 0 && errno == EAGAIN ? 0 : -1);
}

__attribute__((noinline)) void block_sleep(void) {
    struct timespec left = {0, 300 * 1000000L};
    long start = now_ms();
    while (nanosleep(&left, &left) && errno == EINTR) atomic_fetch_add(&eintr_count, 1);
    atomic_store(&slept_ms, now_ms() - start);
}

static void *blocker(void *unused) {
    dp_set_main();
    atomic_store(&target, (int)syscall(SYS_gettid));
    block_sleep();
    block_futex();
    return unused;
}

static void foreign(int sig) {
    (void)sig;
    atomic_fetch_add(&foreign_hits, 1);
}

static pthread_t start(void *(*fn)(void *)) {
    pthread_t thread;
    if (pthread_create(&thread, NULL, fn, NULL)) _exit(90);
    while (!atomic_load(&target)) usleep(1000);
    return thread;
}

static void finish(pthread_t thread) {
    atomic_store(&stop_target, 1);
    pthread_join(thread, NULL);
}

static void (*urge_action(void))(int) {
    struct sigaction current;
    return sigaction(SIGURG, NULL, &current) ? (void (*)(int))-2 : current.sa_handler;
}

static long number_at(const char **p, const char *key) {
    size_t n = strlen(key);
    if (strncmp(*p, key, n)) return -1;
    char *end;
    long value = strtol(*p + n, &end, 10);
    if (end == *p + n || *end != '\n') return -1;
    *p = end + 1;
    return value;
}

// Kept maps lines as AndroidRecord.cs keeps them: six fields, a path that starts with "/",
// not "/memfd:", a positive inode.
static int kept(const char *line, const char *end) {
    char copy[4352];
    if (end - line >= (long)sizeof(copy)) return 0;
    memcpy(copy, line, end - line);
    copy[end - line] = 0;
    char range[64], perms[8], offset[32], dev[32];
    unsigned long inode;
    int path = 0;
    if (sscanf(copy, "%63s %7s %31s %31s %lu %n", range, perms, offset, dev, &inode, &path) != 5 || !path) return 0;
    return inode > 0 && copy[path] == '/' && strncmp(copy + path, "/memfd:", 7) && strchr(range, '-');
}

// Parses a sample: the crash record without signal, code and fault, maps filtered.
// Returns the number of frames, or -1. frames[] gets the addresses.
static int parse_sample(const char *rec, int len, int tid, uintptr_t *frames) {
    if (len <= 0 || len >= (int)sizeof(sample) || strncmp(rec, "duckpanel-native 1\n", 19)) return -1;
    const char *p = rec + 19, *stop = rec + len;
    if (number_at(&p, "pid ") != getpid() || number_at(&p, "tid ") != tid) return -1;
    long when = number_at(&p, "time ");
    if (when < 0 || labs(when / 1000 - (long)time(NULL)) > 60) return -1;
    long context = number_at(&p, "context ");
    if (context < 0 || context > 12 * 1024 || p + context >= stop) return -1;
    p += context;
    if (*p++ != '\n') return -1;
    int count = 0;
    for (const char *end; strncmp(p, "frames-end\n", 11); p = end + 1) {
        end = memchr(p, '\n', stop - p);
        if (!end || strncmp(p, "frame 0x", 8) || !hex(p + 8, end) || count == 100) return -1;
        frames[count++] = strtoul(p + 8, NULL, 16);
    }
    p += 11;
    if (strncmp(p, "maps\n", 5)) return -1;
    for (p += 5; strncmp(p, "maps-end\n", 9); p++) {
        const char *end = memchr(p, '\n', stop - p);
        if (!end || !kept(p, end)) return -1;
        p = end;
    }
    return p + 9 == stop && count ? count : -1;
}

static int in_maps(const char *rec, int len, uintptr_t address) {
    const char *p = strstr(rec, "\nmaps\n");
    for (p = p ? p + 6 : NULL; p && p < rec + len && strncmp(p, "maps-end", 8);) {
        char *end;
        uintptr_t low = strtoul(p, &end, 16), high = strtoul(end + 1, NULL, 16);
        if (low <= address && address < high) return 1;
        p = strchr(p, '\n');
        if (p) p++;
    }
    return 0;
}

static int names_any(uintptr_t *frames, int count, const char *const *list) {
    for (int i = 0; i < count; i++)
        for (const char *const *name = list; *name; name++)
            if (symbol(frames[i], *name)) return 1;
    return 0;
}

static int sample_ok(int length, const char *const *list) {
    uintptr_t frames[100];
    int count = parse_sample(sample, length, atomic_load(&target), frames);
    if (count < 3 || !names_any(frames, count, list)) return 0;
    for (int i = 0; i < count; i++)
        if (symbol(frames[i], list[0])) return in_maps(sample, length, frames[i]);
    return 1;
}

static void keep(int length) {
    int file = open("record", O_WRONLY | O_CREAT | O_TRUNC, 0600);
    if (length > 0) write(file, sample, length);
    close(file);
}

static long maps_size(void) {
    int file = open("/proc/self/maps", O_RDONLY);
    long total = 0;
    for (ssize_t n; (n = read(file, data, 65536)) > 0;) total += n;
    close(file);
    return total;
}

#define EXPECT(stage, cond) do { if (!(cond)) { printf("  failed at stage %d\n", stage); fflush(stdout); _exit(stage); } } while (0)

static void sampler(enum scenario which) {
    setvbuf(stdout, NULL, _IONBF, 0);
    alarm(20);
    static const char *const spins[] = {"spin_c", "spin_b", "spin_a", NULL};
    if (which == SAMPLE_FOREIGN_BEFORE) {
        signal(SIGURG, foreign);
        EXPECT(1, dp_install("record") && urge_action() == foreign);
        pthread_t thread = start(spinner);
        EXPECT(2, dp_sample_main(sample, sizeof(sample)) == 0);
        dp_uninstall();
        EXPECT(3, urge_action() == foreign && atomic_load(&foreign_hits) == 0);
        finish(thread);
        _exit(0);
    }
    if (which == SAMPLE_RESTORE) {
        EXPECT(1, urge_action() == SIG_DFL && dp_install("record") && urge_action() != SIG_DFL);
        dp_uninstall();
        EXPECT(2, urge_action() == SIG_DFL);
        signal(SIGURG, SIG_IGN);
        EXPECT(3, dp_install("record") && urge_action() != SIG_IGN);
        pthread_t thread = start(spinner);
        int n = dp_sample_main(sample, sizeof(sample));
        keep(n);
        EXPECT(4, sample_ok(n, spins));
        dp_uninstall();
        EXPECT(5, urge_action() == SIG_IGN && dp_sample_main(sample, sizeof(sample)) == 0);
        finish(thread);
        _exit(0);
    }
    if (which == SAMPLE_NO_MAIN) {
        EXPECT(1, dp_install("record") && dp_sample_main(sample, sizeof(sample)) == 0);
        dp_set_main();
        EXPECT(2, dp_sample_main(sample, sizeof(sample)) == 0);
        dp_uninstall();
        // Not installed: a main thread alone is not enough.
        pthread_t thread = start(spinner);
        EXPECT(3, dp_sample_main(sample, sizeof(sample)) == 0);
        finish(thread);
        _exit(0);
    }
    if (which == SAMPLE_TRACED) {
        // The test runner becomes the tracer; no signal reaches the child, so it never stops.
        if (ptrace(PTRACE_TRACEME, 0, NULL, NULL)) _exit(77);
        EXPECT(1, dp_install("record"));
        pthread_t thread = start(spinner);
        EXPECT(2, dp_sample_main(sample, sizeof(sample)) == 0);
        finish(thread);
        _exit(0);
    }
    EXPECT(1, dp_install("record"));
    if (which == SAMPLE_BLOCKED) {
        pthread_t thread = start(blocker);
        static const char *const sleeps[] = {"block_sleep", "blocker", NULL};
        static const char *const waits[] = {"block_futex", "blocker", NULL};
        usleep(30000);
        for (int i = 0; i < 5; i++, usleep(20000)) {
            int n = dp_sample_main(sample, sizeof(sample));
            keep(n);
            EXPECT(10 + i, sample_ok(n, sleeps));
        }
        while (atomic_load(&slept_ms) < 0) usleep(1000);
        usleep(50000);
        for (int i = 0; i < 5; i++, usleep(20000)) {
            int n = dp_sample_main(sample, sizeof(sample));
            keep(n);
            EXPECT(20 + i, sample_ok(n, waits));
        }
        EXPECT(30, atomic_load(&blocked_result) == 1);
        atomic_store(&blocked_word, 1);
        syscall(SYS_futex, &blocked_word, FUTEX_WAKE_PRIVATE, 1, NULL, NULL, 0);
        pthread_join(thread, NULL);
        printf("  slept %ld ms for 300 ms, %d EINTR restarts, futex result %d\n", atomic_load(&slept_ms),
               atomic_load(&eintr_count), atomic_load(&blocked_result));
        // The sleep took its full time and SA_RESTART restarted the untimed futex wait.
        EXPECT(31, atomic_load(&slept_ms) >= 300 && atomic_load(&slept_ms) < 1000 && atomic_load(&blocked_result) == 0);
        _exit(0);
    }
    pthread_t thread = start(which == SAMPLE_DEEP ? deep_spinner : which == SAMPLE_TIMEOUT ? masked_spinner : spinner);
    if (which == SAMPLE_DEEP) {
        uintptr_t frames[100];
        int n = dp_sample_main(sample, sizeof(sample));
        keep(n);
        EXPECT(2, parse_sample(sample, n, atomic_load(&target), frames) == 100 && sample_ok(n, spins));
    }
    if (which == SAMPLE_TIMEOUT) {
        long begin = now_ms();
        int n = dp_sample_main(sample, sizeof(sample));
        long took = now_ms() - begin;
        printf("  timed out after %ld ms\n", took);
        EXPECT(2, n == 0 && took >= 200 && took < 400 && atomic_load(&dp_served) == 0);
        // The late delivery finds no request and serves nothing; the next sample is fresh.
        ask(UNBLOCK);
        EXPECT(3, atomic_load(&dp_served) == 0);
        n = dp_sample_main(sample, sizeof(sample));
        keep(n);
        EXPECT(4, sample_ok(n, spins) && atomic_load(&dp_served) == 1);
    }
    if (which == SAMPLE_SPIN) {
        int n = dp_sample_main(sample, sizeof(sample));
        keep(n);
        EXPECT(2, sample_ok(n, spins) && !strstr(sample, "\nsignal ") && !memchr(sample, 0, n));
        printf("  sample record %d bytes; /proc/self/maps %ld bytes\n", n, maps_size());
    }
    if (which == SAMPLE_SMALL) {
        int n = dp_sample_main(sample, sizeof(sample));
        EXPECT(2, n > 0 && dp_sample_main(sample, n) > 0);
        memset(sample, 'z', sizeof(sample));
        EXPECT(3, dp_sample_main(sample, n - 20) == 0 && dp_sample_main(sample, 1) == 0 &&
                      dp_sample_main(NULL, 1 << 20) == 0 && dp_sample_main(sample, 0) == 0);
        EXPECT(4, dp_sample_main(sample, sizeof(sample)) > 0);
    }
    if (which == SAMPLE_FOREIGN_AFTER) {
        signal(SIGURG, foreign);
        EXPECT(2, dp_sample_main(sample, sizeof(sample)) == 0);
        usleep(50000);
        EXPECT(3, atomic_load(&foreign_hits) == 0);
        dp_uninstall();
        EXPECT(4, urge_action() == foreign && atomic_load(&foreign_hits) == 0);
    }
    if (which == SAMPLE_UNSOLICITED) {
        // Default SIGURG ignores; ours chains to it and records nothing.
        syscall(SYS_tgkill, getpid(), atomic_load(&target), SIGURG);
        kill(getpid(), SIGURG);
        usleep(50000);
        int n = dp_sample_main(sample, sizeof(sample));
        keep(n);
        EXPECT(2, sample_ok(n, spins));
        for (int i = 0; i < 50; i++) syscall(SYS_tgkill, getpid(), atomic_load(&target), SIGURG);
        usleep(20000);
        n = dp_sample_main(sample, sizeof(sample));
        EXPECT(3, sample_ok(n, spins));
        // With a request pending, a SIGURG that is not the sampler's tgkill to the main thread
        // serves nothing: the request times out. kill() from the main thread (code), tgkill to
        // another thread (thread), and SI_TKILL forged with another pid (sender).
        dp_sampling = hook;
        for (int mode = HOOK_KILL; mode <= HOOK_FORGE; mode++) {
            atomic_store(&hook_mode, mode);
            int served = atomic_load(&dp_served);
            long begin = now_ms();
            n = dp_sample_main(sample, sizeof(sample));
            long took = now_ms() - begin;
            EXPECT(10 * mode, n == 0 && took >= 200 && took < 1000 && atomic_load(&dp_served) == served);
            atomic_store(&hook_mode, HOOK_NONE);
            n = dp_sample_main(sample, sizeof(sample));
            EXPECT(10 * mode + 1, sample_ok(n, spins) && atomic_load(&dp_served) == served + 1);
        }
        EXPECT(40, forge_result == 0);
        dp_sampling = NULL;
    }
    if (which == SAMPLE_NESTED) {
        // A second caller while the first copies the frames gets nothing.
        dp_sampling = hook;
        atomic_store(&hook_mode, HOOK_NESTED);
        int n = dp_sample_main(sample, sizeof(sample));
        keep(n);
        EXPECT(2, sample_ok(n, spins) && atomic_load(&nested_result) == 0);
        dp_sampling = NULL;
        n = dp_sample_main(sample, sizeof(sample));
        EXPECT(3, sample_ok(n, spins));
    }
    if (which == SAMPLE_STRESS) {
        for (int i = 0; i < 200; i++, usleep(5000)) {
            int n = dp_sample_main(sample, sizeof(sample));
            if (!sample_ok(n, spins)) keep(n);
            EXPECT(2, sample_ok(n, spins));
        }
    }
    finish(thread);
    dp_uninstall();
    _exit(0);
}

static int test(enum scenario which) {
    if (which == PAC) return pac();
    if (which >= SAMPLE_SPIN) {
        size = 0;
        unlink("record");
        fflush(stdout);
        pid_t pid = fork();
        if (!pid) sampler(which);
        int status;
        if (pid < 0 || waitpid(pid, &status, 0) != pid) return 0;
        int fd = open("record", O_RDONLY);
        ssize_t n = fd < 0 ? 0 : read(fd, data, sizeof(data) - 1);
        if (fd >= 0) close(fd);
        size = n > 0 ? n : 0;
        if (which == SAMPLE_TRACED && WIFEXITED(status) && WEXITSTATUS(status) == 77) return -1;
        if (!WIFEXITED(status) || WEXITSTATUS(status)) printf("  child status 0x%x\n", status);
        return WIFEXITED(status) && !WEXITSTATUS(status);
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
    if (which == DEEP) return frame_count == 100;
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
        if (ok < 0) printf("SKIP %s (%s)\n", names[i], i == PAC ? "no pointer authentication" : "ptrace refused");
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
