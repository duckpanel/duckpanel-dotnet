#include <mach/mach.h>
#include <mach-o/dyld.h>
#include <pthread.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

int dp_install(const char *);
void dp_uninstall(void);
void dp_set_context(const unsigned char *, int);
void dp_set_main(void);
int dp_sample_main(char *, int);
extern int dp_fault, dp_fail_state, dp_traced;

#define CHECK(x) do { if (!(x)) { fprintf(stderr, "failed: %s\n", #x); _exit(90); } } while (0)
#define NOINLINE __attribute__((noinline))
#ifdef __arm64__
#define CPU "arm64"
#else
#define CPU "x86_64"
#endif
static char path[] = ".cache/native/record.XXXXXX", record[65536];
static int marker;
static struct sigaction saved;
static volatile sig_atomic_t moved;
static volatile int *volatile bad;

static void read_record(void) {
    FILE *f = fopen(path, "r");
    CHECK(f);
    record[fread(record, 1, sizeof record - 1, f)] = 0;
    fclose(f);
}

static NOINLINE void *fault(void *arg) {
    *bad = 1;
    return arg;
}

static volatile sig_atomic_t later;

static void previous(int sig, siginfo_t *info, void *ctx) {
    (void)info;
    (void)ctx;
    struct sigaction current;
    sigaction(sig, NULL, &current);
    if (later || current.sa_sigaction == saved.sa_sigaction)
        write(marker, "!", 1);
    struct sigaction reset = {.sa_handler = SIG_DFL};
    sigaction(sig, &reset, NULL);
}

static void recover(int sig, siginfo_t *info, void *ctx) {
    if (moved++ >= 1000) {
        previous(sig, info, ctx);
        return;
    }
    ucontext_t *u = ctx;
#ifdef __arm64__
    u->uc_mcontext->__ss.__pc += 4;
#else
    u->uc_mcontext->__ss.__rip += 2;
#endif
}

static void chain(int sig, siginfo_t *info, void *ctx) {
    write(marker, "!", 1);
    saved.sa_sigaction(sig, info, ctx);
}

static void set(void (*fn)(int, siginfo_t *, void *)) {
    struct sigaction sa = {.sa_sigaction = fn, .sa_flags = SA_SIGINFO};
    CHECK(!sigaction(SIGSEGV, &sa, &saved));
}

static atomic_int ready, done;
extern atomic_int dp_waiting;

static void slow_recover(int sig, siginfo_t *info, void *ctx) {
    ready = 1;
    while (!dp_waiting) {}
    nanosleep(&(struct timespec){.tv_nsec = 100000000}, NULL);
    recover(sig, info, ctx);
}

static void *trap_worker(void *unused) {
    (void)unused;
    while (!ready) {}
    __builtin_trap();
}

static thread_t main_port;
static NOINLINE void c(void) { ready = 1; while (!done) {} }
static NOINLINE void b(void) { c(); CHECK(done); }
static NOINLINE void a(void) { b(); CHECK(done); }

static void *sample(void *unused) {
    while (!ready) {}
    int n = dp_sample_main(record, sizeof record);
    thread_basic_info_data_t state;
    mach_msg_type_number_t count = THREAD_BASIC_INFO_COUNT;
    CHECK(!thread_info(main_port, THREAD_BASIC_INFO, (thread_info_t)&state, &count));
    CHECK(!state.suspend_count);
    done = 1;
    if (dp_fail_state || dp_traced) CHECK(n == 0);
    else {
        CHECK(n > 0);
        FILE *f = fopen(path, "w");
        CHECK(f && fwrite(record, 1, n, f) == (size_t)n);
        fclose(f);
    }
    return unused;
}

enum test { MAIN, WORKER, ABORT, TRAP, PREVIOUS, MOVE, ALT, LATER, UNINSTALL, CHAIN, NESTED, MOVE_NESTED, CONCURRENT, REINSTALL, SAMPLE, FAILURE, TRACED };
static void child(enum test t) {
    pthread_t thread;
    static char stack[65536];
    stack_t alt = {.ss_sp = stack, .ss_size = sizeof stack};
    if (t == ALT) CHECK(!sigaltstack(&alt, NULL));
    if (t == PREVIOUS || t == NESTED) set(previous);
    if (t == MOVE || t == MOVE_NESTED) set(recover);
    if (t == CONCURRENT) set(slow_recover);
    CHECK(dp_install(path));
    CHECK(!sigaction(SIGSEGV, NULL, &saved));
    dp_set_context((const unsigned char *)"{}", 2);
    switch (t) {
    case WORKER:
        CHECK(!pthread_create(&thread, NULL, fault, NULL));
        pthread_join(thread, NULL);
        break;
    case ABORT: abort();
    case TRAP: __builtin_trap();
    case REINSTALL:
        CHECK(dp_install(path) == 1);
        break;
    case CONCURRENT:
        CHECK(!pthread_create(&thread, NULL, trap_worker, NULL));
        // Fall through to a single recoverable fault.
    case MOVE: case MOVE_NESTED:
        for (int i = 0; i < (t == CONCURRENT ? 1 : 1000); i++) {
#ifdef __arm64__
            __asm__ volatile("str wzr, [%0]" :: "r"(bad) : "memory");
#else
            __asm__ volatile("movl %%eax, (%%rax)" :: "a"(bad) : "memory");
#endif
        }
        if (t == CONCURRENT) { pthread_join(thread, NULL); break; }
        read_record();
        CHECK(strstr(record, "\nend\nvoid\n") && strlen(record) < 4096);
        dp_set_context(NULL, 0);
        dp_fault = t == MOVE_NESTED;
        fault(NULL);
        break;
    case ALT:
        CHECK(!sigaltstack(NULL, &alt) && alt.ss_sp == stack && alt.ss_size == sizeof stack);
        break;
    case LATER: case UNINSTALL:
        later = 1;
        set(previous);
        if (t == UNINSTALL) dp_uninstall();
        raise(SIGSEGV);
        break;
    case SAMPLE: case FAILURE: case TRACED:
        CHECK(!dp_sample_main(record, sizeof record));
        main_port = pthread_mach_thread_np(pthread_self());
        dp_set_main();
        dp_fail_state = t == FAILURE;
        dp_traced = t == TRACED;
        CHECK(!pthread_create(&thread, NULL, sample, NULL));
        a();
        CHECK(!pthread_join(thread, NULL));
        break;
    default:
        if (t == CHAIN) set(chain);
        dp_fault = t == NESTED;
        fault(NULL);
    }
    _exit(0);
}

static int binary(char *command) {
    const struct mach_header_64 *h = (void *)_dyld_get_image_header(0);
    const struct load_command *lc = (void *)(h + 1);
    char uuid[33] = "";
    for (unsigned i = 0; i < h->ncmds; i++) {
        if (lc->cmd == LC_UUID)
            for (int j = 0; j < 16; j++)
                sprintf(uuid + j*2, "%02x", ((const struct uuid_command *)lc)->uuid[j]);
        lc = (void *)((const char *)lc + lc->cmdsize);
    }
    unsigned idx, module;
    unsigned long base, addr;
    char id[33], expected[128];
    snprintf(expected, sizeof expected, "%s " CPU " 1 native_test\n", uuid);
    for (char *p = record; (p = strstr(p, "module ")); p++) {
        if (sscanf(p, "module %u %lx %32s", &idx, &base, id) != 3 || strcmp(id, uuid)) continue;
        if (!strstr(p, expected) || base != (unsigned long)h) return 0;
        sprintf(command, "xcrun atos -arch " CPU " -o .cache/native/native_test -l 0x%lx", base);
        int found = 0;
        for (char *q = record; (q = strstr(q, "frame ")); q++)
            if (sscanf(q, "frame %lx %u", &addr, &module) == 2 && module == idx) {
                sprintf(command + strlen(command), " 0x%lx", addr - (found != 0));
                found++;
            }
        return found;
    }
    return 0;
}

static int verify(enum test t, int status, int marked) {
    char cmd[4096], line[512];
    read_record();
    if (strchr(record, '/')) return 0;
    if ((t == PREVIOUS || t == CHAIN || t == MOVE || t == LATER || t == UNINSTALL) && !marked) return 0;
    if (t >= REINSTALL || t == ALT || t == LATER || t == UNINSTALL) {
        if (!WIFEXITED(status) || WEXITSTATUS(status)) return 0;
        if (t != SAMPLE) return !*record;
        if (!binary(cmd)) return 0;
        FILE *f = popen(cmd, "r");
        if (!f) return 0;
        int i = 0;
        while (fgets(line, sizeof line, f))
            if (i < 3 && line[0] == "cba"[i] && line[1] == ' ') i++;
        int status = pclose(f);
        if (status || i != 3) fprintf(stderr, "atos status %d, matched %d frames\n%s", status, i, record);
        return !status && i == 3;
    }
    int sig = WTERMSIG(status);
    if (!WIFSIGNALED(status) || ((t == TRAP || t == CONCURRENT) ? sig != SIGTRAP && sig != SIGILL :
        sig != (t == ABORT ? SIGABRT : SIGSEGV))) return 0;
    snprintf(line, sizeof line, "duckpanel-native 1\nsignal %d\ncode ", sig);
    if (strncmp(record, line, strlen(line)) || strstr(record + 1, "duckpanel-native") ||
        !strstr(record, "\ntime ") || !strstr(record, (t == MOVE || t == MOVE_NESTED) ? "context 0\n\n" : "context 2\n{}\n")) return 0;
    if (t == MOVE_NESTED) {
        const char *context = strstr(record, "context 0\n\n");
        return !strstr(record, "\nvoid\n") && !strcmp(context, "context 0\n\n");
    }
    if (t == NESTED) return !marked && !strstr(record, "frame ");
    char *end = strstr(record, "\nend\n");
    return end && !end[5] && ((t != MAIN && t != WORKER) || binary(cmd));
}

int main(void) {
    const char *names[] = {"main", "worker", "abort", "trap", "previous", "move", "altstack",
        "later", "uninstall", "chain", "nested", "move then nested", "concurrent", "reinstall", "sample", "get_state failure", "traced flag"};
    int fd = mkstemp(path), failed = 0;
    CHECK(fd >= 0);
    for (int t = MAIN; t <= TRACED; t++) {
        if (getenv("DP_CASE") && strcmp(getenv("DP_CASE"), names[t])) continue;
        int pipefd[2], status;
        CHECK(!ftruncate(fd, 0) && !pipe(pipefd));
        marker = pipefd[1];
        fflush(stdout);
        pid_t pid = fork();
        CHECK(pid >= 0);
        if (!pid) child(t);
        close(marker);
        int ticks = 500;
        while (ticks && !waitpid(pid, &status, WNOHANG)) { usleep(10000); ticks--; }
        if (!ticks) { kill(pid, SIGKILL); waitpid(pid, &status, 0); }
        char ch;
        int ok = ticks && verify(t, status, read(pipefd[0], &ch, 1) == 1);
        close(pipefd[0]);
        printf("%s %s\n", ok ? "PASS" : "FAIL", names[t]);
        failed |= !ok;
    }
    unlink(path);
    return failed;
}
