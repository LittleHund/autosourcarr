#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <glob.h>
#include <linux/audit.h>
#include <linux/capability.h>
#include <linux/filter.h>
#include <linux/sched.h>
#include <linux/seccomp.h>
#include <limits.h>
#include <netinet/in.h>
#include <poll.h>
#include <signal.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/time.h>
#include <sys/uio.h>
#include <sys/wait.h>
#include <unistd.h>

/*
 * Process repair runner: Landlock (ABI >= 6: TCP port rules plus signal and abstract-socket
 * scoping, all required), no_new_privs, empty capabilities, seccomp, a connect() gate and a
 * signal gate.
 *
 *   repair-runner <job-dir> <proxy-port> -- <program> [args...]
 *
 * Landlock network rules match a TCP port, never an address, so "connect only to the proxy
 * port" alone would still allow 203.0.113.9:<proxy-port>. The runner therefore stays as a
 * small supervisor: the program's connect() calls are delivered to it through a seccomp user
 * notification and it compares the requested address with 127.0.0.1:<proxy-port>. For an allowed
 * request it creates its OWN TCP socket, connects that to its own constant proxy address and
 * installs it over the program's descriptor number (SECCOMP_IOCTL_NOTIF_ADDFD with SETFD), then
 * answers the program's connect() with success. The program's argument memory is only read to
 * choose allow or deny; it never decides where a socket goes, so rewriting it after the check
 * cannot redirect the connection. The program's own connect() never runs.
 * Landlock still limits both processes to the proxy port as the second layer.
 *
 * 0.6.0: the gate used to connect a duplicate of the program's socket taken with pidfd_getfd,
 * which Docker's default seccomp profile allows only with CAP_SYS_PTRACE, so the runner could not
 * start in a container with cap_drop: [ALL]. Nothing here needs a capability or a custom seccomp
 * profile now; what the supervisor calls and why Docker's default profile allows it without
 * capabilities (Moby default.json, unconditional list unless noted):
 *   seccomp(SET_MODE_FILTER, NEW_LISTENER)  unconditional; needs no_new_privs (set) instead of CAP_SYS_ADMIN
 *   ioctl on the listener (NOTIF_RECV/ID_VALID/ADDFD/SEND)  ioctl is unconditional; the listener is our own fd
 *   process_vm_readv  allowed on kernels >= 4.8 without a capability; when a profile refuses it
 *     (EPERM/ENOSYS) the same bytes are read from /proc/<tid>/mem with openat + pread64
 *   openat/read/pread64/readlink on /proc/<tid>/{mem,fd,fdinfo,stat}  unconditional; the kernel's
 *     ptrace access check decides (same uid, the program is our dumpable child, our Landlock
 *     domain is the parent of its domain; Yama ptrace_scope 0 or 1 allows a parent, 2 and 3 do not)
 *   socket(AF_INET/AF_INET6, SOCK_STREAM), setsockopt, fcntl, connect, close  unconditional
 *   pidfd_open (only to poll for the program's exit), poll, wait4, kill  unconditional
 *   landlock_*, prctl, capset, setpgid, setrlimit/prlimit64, close_range, socketpair,
 *     sendmsg/recvmsg, fork (clone without namespace flags), execve  unconditional
 * The kernel side (ADDFD with SETFD: Linux 5.9) is implied by the Landlock ABI 6 requirement (6.12).
 * Start-up proves that the program's memory is readable and refuses to run otherwise.
 *
 * What the replacement changes for the program: socket options set before connect() are not
 * carried over (the file status flag O_NONBLOCK and close-on-exec are), a non-blocking connect()
 * returns 0 instead of EINPROGRESS, and other descriptors duplicated from the same socket before
 * connect() stay unconnected. Curl and the JDK's HTTP clients connect first and do not depend on
 * any of these.
 *
 * Signals: the program runs as the app's uid, so without scoping it could kill the app.
 * Landlock's signal scope (ABI 6) is the in-kernel rule and is required. Seccomp is a second,
 * independent layer: kill/tgkill/rt_(tg)sigqueueinfo aimed at the program itself or at its own
 * process group are allowed in BPF; every other target goes to the supervisor, which lets the
 * call continue only when the target is in the run's process group (setsid/setpgid are denied,
 * so only the run's own processes can be in it) and answers EPERM otherwise.
 * pidfd_send_signal is refused with ENOSYS (callers fall back to kill).
 */

/* Stable Landlock layout; no dependency on newer host UAPI headers. */
struct as_ruleset { uint64_t fs, net, scoped; };
struct as_path { uint64_t access; int32_t parent_fd; } __attribute__((packed));
struct as_port { uint64_t access; uint64_t port; };
#define AS_LL_CREATE 444
#define AS_LL_ADD 445
#define AS_LL_RESTRICT 446
#define AS_RULE_PATH 1
#define AS_RULE_PORT 2
#define AS_EXEC (1ULL << 0)
#define AS_WRITE (1ULL << 1)
#define AS_READ (1ULL << 2)
#define AS_DIR (1ULL << 3)
#define AS_REMOVE_DIR (1ULL << 4)
#define AS_REMOVE_FILE (1ULL << 5)
#define AS_MAKE_DIR (1ULL << 7)
#define AS_MAKE_REG (1ULL << 8)
#define AS_MAKE_FIFO (1ULL << 10)
#define AS_MAKE_SYM (1ULL << 12)
#define AS_REFER (1ULL << 13)
#define AS_TRUNCATE (1ULL << 14)
#define AS_IOCTL (1ULL << 15)
#define AS_FILE_RIGHTS (AS_EXEC | AS_WRITE | AS_READ | AS_TRUNCATE | AS_IOCTL)
#define AS_NET_BIND 1ULL
#define AS_NET_CONNECT 2ULL
#define AS_SCOPE_ALL 3ULL
#define AS_MIN_ABI 6
#define AS_RX (AS_READ | AS_DIR | AS_EXEC)
#define AS_RO (AS_READ | AS_DIR)
#define AS_JOB (AS_EXEC | AS_WRITE | AS_READ | AS_DIR | AS_REMOVE_DIR | AS_REMOVE_FILE | AS_MAKE_DIR \
    | AS_MAKE_REG | AS_MAKE_FIFO | AS_MAKE_SYM | AS_REFER | AS_TRUNCATE)
#define AS_JOB_SCOPE "/source-maintenance/runner-jobs/"
/* Stable seccomp ADDFD layout (Linux 5.9); no dependency on newer host UAPI headers. */
struct as_addfd { uint64_t id; uint32_t flags, srcfd, newfd, newfd_flags; };
#define AS_ADDFD_SETFD 1U
#define AS_NOTIF_ADDFD _IOW('!', 3, struct as_addfd)
#define AS_CONNECT_SECONDS 10
#define AS_NS_FLAGS (CLONE_NEWNS | CLONE_NEWUTS | CLONE_NEWIPC | CLONE_NEWUSER | CLONE_NEWPID \
    | CLONE_NEWNET | CLONE_NEWCGROUP)

static uint64_t handled_fs;
static int landlock_abi;
static uint64_t scoped_rights = AS_SCOPE_ALL;
/* Collected before any domain: inside one, /etc itself is no longer listable. */
static glob_t java_config;
static int java_config_found;
/* Start-up proof that the supervisor reads the program's memory, not its own. */
static volatile uint64_t gate_canary;
/* Test builds can force the /proc/<tid>/mem path. */
static int proc_memory_only;

static void fail(const char *stage)
{
    perror(stage);
    _exit(78);
}

static void refuse(const char *message)
{
    fprintf(stderr, "repair-runner: %s\n", message);
    _exit(78);
}

static void allow_path(int ruleset, const char *path, uint64_t access, int optional)
{
    int fd = open(path, O_PATH | O_CLOEXEC);
    if (fd < 0) {
        if (optional && errno == ENOENT)
            return;
        fail(path);
    }
    struct stat info;
    if (fstat(fd, &info) != 0)
        fail("Cannot inspect fixed sandbox path");
    if (!S_ISDIR(info.st_mode))
        access &= AS_FILE_RIGHTS;
    struct as_path rule = { .access = access & handled_fs, .parent_fd = fd };
    if (syscall(AS_LL_ADD, ruleset, AS_RULE_PATH, &rule, 0) != 0)
        fail("Cannot add sandbox path rule");
    close(fd);
}

static int valid_hex(const char *value, size_t length)
{
    if (strlen(value) != length)
        return 0;
    for (size_t i = 0; i < length; ++i)
        if (!(value[i] >= '0' && value[i] <= '9') && !(value[i] >= 'a' && value[i] <= 'f'))
            return 0;
    return 1;
}

/* JAVA_TOOL_OPTIONS has no portable quoting; job paths stay in a plain alphabet. */
static int plain_path(const char *value)
{
    for (const char *c = value; *c; ++c)
        if (!((*c >= 'a' && *c <= 'z') || (*c >= 'A' && *c <= 'Z') || (*c >= '0' && *c <= '9')
              || *c == '/' || *c == '.' || *c == '_' || *c == '-'))
            return 0;
    return 1;
}

static int beneath(const char *path, const char *root)
{
    size_t length = strlen(root);
    return strncmp(path, root, length) == 0 && (path[length] == '/' || path[length] == '\0');
}

static unsigned proxy_port(const char *value)
{
    if (!value || value[0] < '1' || value[0] > '9' || strlen(value) > 5)
        refuse("Invalid proxy port");
    unsigned long parsed = 0;
    for (const char *c = value; *c; ++c) {
        if (*c < '0' || *c > '9')
            refuse("Invalid proxy port");
        parsed = parsed * 10 + (unsigned long)(*c - '0');
    }
    if (parsed < 1024 || parsed > 65535)
        refuse("Proxy port must be within 1024-65535");
    return (unsigned)parsed;
}

static void lower_limit(int resource, rlim_t requested)
{
    struct rlimit existing;
    if (getrlimit(resource, &existing) != 0)
        fail("Cannot inspect inherited repair ceiling");
    if (existing.rlim_cur != RLIM_INFINITY && requested > existing.rlim_cur)
        requested = existing.rlim_cur;
    if (existing.rlim_max != RLIM_INFINITY && requested > existing.rlim_max)
        requested = existing.rlim_max;
    struct rlimit bounded = { requested, requested };
    if (setrlimit(resource, &bounded) != 0)
        fail("Cannot preserve inherited repair ceiling");
}

static void arm_parent(pid_t expected)
{
    /* An already-dead parent emits no later event: check around setup as well. */
    int signal_number = 0;
    if (getppid() != expected || prctl(PR_SET_PDEATHSIG, SIGKILL, 0, 0, 0) != 0
        || prctl(PR_GET_PDEATHSIG, &signal_number, 0, 0, 0) != 0 || signal_number != SIGKILL
        || getppid() != expected) {
        errno = ESRCH;
        fail("Repair parent lifetime guard is unavailable");
    }
}

static char *jdk_root(const char *program)
{
    /* /usr/lib/jvm/<jdk>/bin/java or /opt/<jdk>/bin/java -> the JDK directory. */
    if (!beneath(program, "/usr/lib/jvm") && !beneath(program, "/opt"))
        return NULL;
    char *root = strdup(program);
    if (!root)
        fail("Cannot inspect program root");
    char *slash = strrchr(root, '/');
    if (slash && slash != root) {
        *slash = '\0';
        slash = strrchr(root, '/');
        if (slash && strcmp(slash, "/bin") == 0 && slash != root) {
            *slash = '\0';
            if (strcmp(root, "/opt") != 0 && strcmp(root, "/usr/lib/jvm") != 0 && strncmp(root, "/opt/autosourcarr", 17) != 0)
                return root;
        }
    }
    free(root);
    return NULL;
}

/* The supervisor's domain is a superset of the program's domain: nested domains intersect. */
static int build_ruleset(const char *job, const char *jdk, unsigned port, int supervisor)
{
    struct as_ruleset policy = {
        .fs = handled_fs, .net = AS_NET_BIND | AS_NET_CONNECT, .scoped = scoped_rights
    };
    int ruleset = (int)syscall(AS_LL_CREATE, &policy, sizeof policy, 0);
    if (ruleset < 0)
        fail("Cannot create repair restriction domain");
    const char *executable[] = { "/usr", "/lib", "/lib64", "/bin", "/etc/alternatives", "/opt/java", NULL };
    for (size_t i = 0; executable[i]; ++i)
        allow_path(ruleset, executable[i], AS_RX, 1);
    if (jdk)
        allow_path(ruleset, jdk, AS_RX, 0);
    const char *readonly[] = { "/etc/ld.so.cache", "/etc/ssl", "/etc/ca-certificates",
        "/proc/cpuinfo", "/proc/meminfo", "/sys/devices/system/cpu", NULL };
    for (size_t i = 0; readonly[i]; ++i)
        allow_path(ruleset, readonly[i], AS_RO, 1);
    for (size_t i = 0; java_config_found && i < java_config.gl_pathc; ++i)
        allow_path(ruleset, java_config.gl_pathv[i], AS_RO, 1);
    /* The supervisor reads a notifying thread's memory, descriptor table and process group
       through /proc/<tid>. */
    allow_path(ruleset, supervisor ? "/proc" : "/proc/self", AS_RO, 0);
    allow_path(ruleset, "/dev/null", AS_READ | AS_WRITE | AS_TRUNCATE, 0);
    allow_path(ruleset, "/dev/urandom", AS_READ, 0);
    allow_path(ruleset, job, AS_JOB, 0);
    struct as_port connect_rule = { .access = AS_NET_CONNECT, .port = port };
    if (syscall(AS_LL_ADD, ruleset, AS_RULE_PORT, &connect_rule, 0) != 0)
        fail("Cannot add sandbox network rule");
    return ruleset;
}

static void enter_domain(int ruleset)
{
    if (syscall(AS_LL_RESTRICT, ruleset, 0) != 0)
        fail("Cannot enter repair restriction domain");
    close(ruleset);
}

/* --- seccomp ------------------------------------------------------------------------------ */

#define AS_ARG(i) (offsetof(struct seccomp_data, args) + 8 * (i))
#define AS_RET(value) BPF_STMT(BPF_RET | BPF_K, (value))
#define AS_ERR(code) AS_RET(SECCOMP_RET_ERRNO | ((code) & SECCOMP_RET_DATA))
#define AS_DENY(nr) BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (nr), 0, 1), AS_ERR(EPERM)
/* Deny when a flag argument carries any bit of mask; otherwise allow this syscall. */
#define AS_DENY_FLAGS(nr, arg, mask, code) \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (nr), 0, 4), \
    BPF_STMT(BPF_LD | BPF_W | BPF_ABS, AS_ARG(arg)), \
    BPF_JUMP(BPF_JMP | BPF_JSET | BPF_K, (mask), 0, 1), \
    AS_ERR(code), \
    AS_RET(SECCOMP_RET_ALLOW)
/* Signal syscalls: allow when arg0 is one of three fixed targets, else ask the supervisor. */
#define AS_SIGNAL(nr, first, second, third) \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (nr), 0, 6), \
    BPF_STMT(BPF_LD | BPF_W | BPF_ABS, AS_ARG(0)), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (first), 3, 0), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (second), 2, 0), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (third), 1, 0), \
    AS_RET(SECCOMP_RET_USER_NOTIF), \
    AS_RET(SECCOMP_RET_ALLOW)
#define AS_HEADER \
    BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 1, 0), \
    AS_RET(SECCOMP_RET_KILL_PROCESS), \
    BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)), \
    BPF_JUMP(BPF_JMP | BPF_JSET | BPF_K, 0x40000000, 0, 1), \
    AS_RET(SECCOMP_RET_KILL_PROCESS)
/* Only TCP over IPv4/IPv6: no UDP/DNS, raw, netlink, packet or Unix-path sockets.
   Landlock network rules cover TCP alone, and Unix sockets ignore them entirely. */
#define AS_TCP_SOCKET_ONLY \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, __NR_socket, 0, 11), \
    BPF_STMT(BPF_LD | BPF_W | BPF_ABS, AS_ARG(0)), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AF_INET, 1, 0), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AF_INET6, 0, 7), \
    BPF_STMT(BPF_LD | BPF_W | BPF_ABS, AS_ARG(1)), \
    BPF_STMT(BPF_ALU | BPF_AND | BPF_K, ~(uint32_t)(SOCK_NONBLOCK | SOCK_CLOEXEC)), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SOCK_STREAM, 0, 4), \
    BPF_STMT(BPF_LD | BPF_W | BPF_ABS, AS_ARG(2)), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, 0, 1, 0), \
    BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, IPPROTO_TCP, 0, 1), \
    AS_RET(SECCOMP_RET_ALLOW), \
    AS_ERR(EACCES)
/* Shared with the launcher's list, minus the socket calls a JVM needs (gated below instead). */
#define AS_COMMON_DENY \
    AS_DENY(__NR_ptrace), AS_DENY(__NR_process_vm_writev), AS_DENY(__NR_kcmp), \
    AS_DENY(__NR_io_uring_setup), AS_DENY(__NR_io_uring_enter), AS_DENY(__NR_io_uring_register), \
    AS_DENY(__NR_bpf), AS_DENY(__NR_perf_event_open), AS_DENY(__NR_userfaultfd), \
    AS_DENY(__NR_mount), AS_DENY(__NR_umount2), AS_DENY(__NR_pivot_root), \
    AS_DENY(__NR_unshare), AS_DENY(__NR_setns), \
    AS_DENY(__NR_keyctl), AS_DENY(__NR_add_key), AS_DENY(__NR_request_key), \
    AS_DENY(__NR_bind), AS_DENY(__NR_listen), AS_DENY(__NR_accept), AS_DENY(__NR_accept4)

static void install_filter(const struct sock_filter *instructions, size_t count, unsigned flags, int *listener)
{
    struct sock_fprog program = { .len = (unsigned short)count, .filter = (struct sock_filter *)instructions };
    long result = syscall(__NR_seccomp, SECCOMP_SET_MODE_FILTER, flags, &program);
    if (result < 0)
        fail("Cannot enforce repair syscall restrictions");
    if (listener)
        *listener = (int)result;
}

static int restrict_program(pid_t self, pid_t group)
{
    /* The kernel reads these pid_t arguments as 32-bit values, as the filter compares them. */
    const uint32_t me = (uint32_t)self, my_group = (uint32_t)-group;
#if !defined(__x86_64__)
#error Repair runner currently requires Linux x86_64.
#endif
    const struct sock_filter instructions[] = {
        AS_HEADER,
        /* Every connect() is decided by the supervisor (see the file comment). */
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, __NR_connect, 0, 1), AS_RET(SECCOMP_RET_USER_NOTIF),
        AS_TCP_SOCKET_ONLY,
        /* TCP Fast Open connects from sendto/sendmsg without connect(). */
        AS_DENY_FLAGS(__NR_sendto, 3, MSG_FASTOPEN, EOPNOTSUPP),
        AS_DENY_FLAGS(__NR_sendmsg, 2, MSG_FASTOPEN, EOPNOTSUPP),
        AS_DENY_FLAGS(__NR_sendmmsg, 3, MSG_FASTOPEN, EOPNOTSUPP),
        /* No new namespaces; clone3 hides its flags in memory, so libc falls back to clone. */
        AS_DENY_FLAGS(__NR_clone, 0, AS_NS_FLAGS, EPERM),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, __NR_clone3, 0, 1), AS_ERR(ENOSYS),
        /* A second listener could answer CONTINUE for this one (the kernel also says EBUSY). */
        AS_DENY_FLAGS(__NR_seccomp, 1, SECCOMP_FILTER_FLAG_NEW_LISTENER, EPERM),
        /* The whole run stays in the runner's process group, so a group kill reaches it. */
        AS_DENY(__NR_setsid), AS_DENY(__NR_setpgid),
        /* Signals reach only this run (see the file comment); kill(0) is the own group. */
        AS_SIGNAL(__NR_kill, 0, me, my_group),
        AS_SIGNAL(__NR_tgkill, me, me, me),
        AS_SIGNAL(__NR_tkill, me, me, me),
        AS_SIGNAL(__NR_rt_sigqueueinfo, me, me, me),
        AS_SIGNAL(__NR_rt_tgsigqueueinfo, me, me, me),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, __NR_pidfd_send_signal, 0, 1), AS_ERR(ENOSYS),
        AS_DENY(__NR_process_vm_readv), AS_DENY(__NR_pidfd_getfd), AS_DENY(__NR_pidfd_open),
        AS_COMMON_DENY,
        AS_RET(SECCOMP_RET_ALLOW)
    };
    int listener = -1;
    install_filter(instructions, sizeof instructions / sizeof instructions[0], SECCOMP_FILTER_FLAG_NEW_LISTENER, &listener);
    return listener;
}

static void restrict_supervisor(void)
{
    /* The supervisor never runs programs; its only sockets are the TCP sockets it connects to
       the proxy for the program (0.6.0), and Landlock holds those to the proxy port. */
    const struct sock_filter instructions[] = {
        AS_HEADER,
        AS_TCP_SOCKET_ONLY, AS_DENY(__NR_socketpair), AS_DENY(__NR_execve), AS_DENY(__NR_execveat),
        AS_DENY(__NR_clone), AS_DENY(__NR_clone3), AS_DENY(__NR_fork), AS_DENY(__NR_vfork),
        AS_DENY(__NR_sendto), AS_DENY(__NR_sendmmsg),
        AS_COMMON_DENY,
        AS_RET(SECCOMP_RET_ALLOW)
    };
    install_filter(instructions, sizeof instructions / sizeof instructions[0], 0, NULL);
}

/* --- descriptor passing ------------------------------------------------------------------- */

static void send_fd(int channel, int fd)
{
    char byte = 'L';
    struct iovec data = { .iov_base = &byte, .iov_len = 1 };
    union { struct cmsghdr header; char space[CMSG_SPACE(sizeof(int))]; } control;
    memset(&control, 0, sizeof control);
    struct msghdr message = { .msg_iov = &data, .msg_iovlen = 1, .msg_control = control.space, .msg_controllen = sizeof control.space };
    struct cmsghdr *header = CMSG_FIRSTHDR(&message);
    header->cmsg_level = SOL_SOCKET;
    header->cmsg_type = SCM_RIGHTS;
    header->cmsg_len = CMSG_LEN(sizeof(int));
    memcpy(CMSG_DATA(header), &fd, sizeof fd);
    if (sendmsg(channel, &message, MSG_NOSIGNAL) != 1)
        fail("Cannot hand the connect gate to the supervisor");
}

static int receive_fd(int channel)
{
    char byte = 0;
    struct iovec data = { .iov_base = &byte, .iov_len = 1 };
    union { struct cmsghdr header; char space[CMSG_SPACE(sizeof(int))]; } control;
    memset(&control, 0, sizeof control);
    struct msghdr message = { .msg_iov = &data, .msg_iovlen = 1, .msg_control = control.space, .msg_controllen = sizeof control.space };
    ssize_t received;
    do received = recvmsg(channel, &message, MSG_CMSG_CLOEXEC);
    while (received < 0 && errno == EINTR);
    struct cmsghdr *header = received == 1 ? CMSG_FIRSTHDR(&message) : NULL;
    if (!header || header->cmsg_level != SOL_SOCKET || header->cmsg_type != SCM_RIGHTS
        || header->cmsg_len != CMSG_LEN(sizeof(int)) || (message.msg_flags & MSG_CTRUNC))
        return -1;
    int fd;
    memcpy(&fd, CMSG_DATA(header), sizeof fd);
    return fd;
}

/* --- supervisor --------------------------------------------------------------------------- */

static int notification_valid(int listener, uint64_t id)
{
    return ioctl(listener, SECCOMP_IOCTL_NOTIF_ID_VALID, &id) == 0;
}

/* Bytes of the program's memory: 0, or -1 when they cannot be read (the caller fails closed). */
static int read_program(pid_t task, uint64_t address, void *buffer, size_t length)
{
    if (!proc_memory_only) {
        struct iovec local = { .iov_base = buffer, .iov_len = length };
        struct iovec remote = { .iov_base = (void *)(uintptr_t)address, .iov_len = length };
        if (process_vm_readv(task, &local, 1, &remote, 1, 0) == (ssize_t)length)
            return 0;
        /* A seccomp profile without process_vm_readv; a ptrace refusal fails below as well. */
        if (errno != EPERM && errno != ENOSYS)
            return -1;
    }
    char path[64];
    snprintf(path, sizeof path, "/proc/%d/mem", (int)task);
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    if (fd < 0)
        return -1;
    ssize_t got = pread(fd, buffer, length, (off_t)address);
    close(fd);
    return got == (ssize_t)length ? 0 : -1;
}

/* 0 and the open flags (O_NONBLOCK, O_CLOEXEC, ...) of the program's descriptor when it is a
   socket; otherwise the errno to answer. Only sockets are replaced. */
static int program_socket(pid_t task, int fd, int *flags)
{
    char path[64], text[512];
    if (fd < 0)
        return EBADF;
    snprintf(path, sizeof path, "/proc/%d/fd/%d", (int)task, fd);
    ssize_t length = readlink(path, text, sizeof text - 1);
    if (length < 0)
        return errno == ENOENT ? EBADF : EACCES;
    text[length] = '\0';
    if (strncmp(text, "socket:[", 8) != 0)
        return ENOTSOCK;
    snprintf(path, sizeof path, "/proc/%d/fdinfo/%d", (int)task, fd);
    int info = open(path, O_RDONLY | O_CLOEXEC);
    if (info < 0)
        return errno == ENOENT ? EBADF : EACCES;
    length = read(info, text, sizeof text - 1);
    close(info);
    if (length <= 0)
        return EACCES;
    text[length] = '\0';
    char *line = strstr(text, "flags:");
    if (!line)
        return EACCES;
    *flags = (int)strtol(line + 6, NULL, 8);
    return 0;
}

static unsigned refusals_logged;

static int decide_connect(int listener, const struct seccomp_notif *request, unsigned port)
{
    uint64_t length = request->data.args[2];
    struct sockaddr_storage requested;
    memset(&requested, 0, sizeof requested);
    if (length < sizeof(sa_family_t) || length > sizeof requested)
        return EINVAL;
    if (read_program((pid_t)request->pid, request->data.args[1], &requested, (size_t)length) != 0)
        return EFAULT;
    if (!notification_valid(listener, request->id))
        return ESRCH;
    int allowed = 0;
    char shown[64] = "unsupported address";
    if (requested.ss_family == AF_INET && length >= sizeof(struct sockaddr_in)) {
        const struct sockaddr_in *v4 = (const struct sockaddr_in *)&requested;
        const unsigned char *a = (const unsigned char *)&v4->sin_addr;
        allowed = v4->sin_addr.s_addr == htonl(INADDR_LOOPBACK) && ntohs(v4->sin_port) == port;
        snprintf(shown, sizeof shown, "%u.%u.%u.%u:%u", a[0], a[1], a[2], a[3], ntohs(v4->sin_port));
    } else if (requested.ss_family == AF_INET6 && length >= sizeof(struct sockaddr_in6)) {
        const struct sockaddr_in6 *v6 = (const struct sockaddr_in6 *)&requested;
        static const unsigned char mapped[16] = { 0,0,0,0,0,0,0,0,0,0,0xff,0xff,127,0,0,1 };
        allowed = memcmp(&v6->sin6_addr, mapped, 16) == 0 && ntohs(v6->sin6_port) == port;
        snprintf(shown, sizeof shown, "[ipv6]:%u", ntohs(v6->sin6_port));
    }
    if (!allowed) {
        if (refusals_logged < 32) {
            ++refusals_logged;
            fprintf(stderr, "repair-runner: refused direct connect to %s (only the egress proxy is reachable)\n", shown);
        }
        return EACCES;
    }
    /* 0.6.0: the supervisor's own socket and its own constant address; never the program's
       socket and never the bytes it just inspected. */
    int descriptor = (int)(uint32_t)request->data.args[0], flags = 0;
    int error = program_socket((pid_t)request->pid, descriptor, &flags);
    if (error)
        return error;
    int domain = requested.ss_family;
    int fresh = socket(domain, SOCK_STREAM | SOCK_CLOEXEC, IPPROTO_TCP);
    if (fresh < 0)
        return errno;
    struct sockaddr_in v4 = { .sin_family = AF_INET, .sin_port = htons((uint16_t)port), .sin_addr = { htonl(INADDR_LOOPBACK) } };
    struct sockaddr_in6 v6 = { .sin6_family = AF_INET6, .sin6_port = htons((uint16_t)port) };
    static const unsigned char mapped[16] = { 0,0,0,0,0,0,0,0,0,0,0xff,0xff,127,0,0,1 };
    memcpy(&v6.sin6_addr, mapped, 16);
    /* The supervisor serves one request at a time: a proxy that does not accept must not stall it. */
    struct timeval limit = { .tv_sec = AS_CONNECT_SECONDS }, unlimited = { 0 };
    int dual = 0, status;
    if ((domain == AF_INET6 && setsockopt(fresh, IPPROTO_IPV6, IPV6_V6ONLY, &dual, sizeof dual) != 0)
        || setsockopt(fresh, SOL_SOCKET, SO_SNDTIMEO, &limit, sizeof limit) != 0) {
        close(fresh);
        return EACCES;
    }
    status = domain == AF_INET ? connect(fresh, (struct sockaddr *)&v4, sizeof v4)
                               : connect(fresh, (struct sockaddr *)&v6, sizeof v6);
    if (status != 0) {
        /* A blocking connect that ran into SO_SNDTIMEO reports EINPROGRESS. */
        error = errno == EINPROGRESS || errno == EINTR || errno == EALREADY ? ETIMEDOUT : errno;
        close(fresh);
        return error;
    }
    if (setsockopt(fresh, SOL_SOCKET, SO_SNDTIMEO, &unlimited, sizeof unlimited) != 0
        || ((flags & O_NONBLOCK) && fcntl(fresh, F_SETFL, O_RDWR | O_NONBLOCK) != 0)) {
        close(fresh);
        return EACCES;
    }
    /* Replaces the program's descriptor (as dup2 would) while it waits in connect(). */
    struct as_addfd install = { .id = request->id, .flags = AS_ADDFD_SETFD, .srcfd = (uint32_t)fresh,
        .newfd = (uint32_t)descriptor, .newfd_flags = (uint32_t)(flags & O_CLOEXEC) };
    int installed = ioctl(listener, AS_NOTIF_ADDFD, &install);
    error = installed == descriptor ? 0 : installed < 0 && errno == ENOENT ? ESRCH : EACCES;
    close(fresh);
    return error;
}

/* Process group of a task (thread ids work too), or -1 when it is gone or unreadable. */
static pid_t task_group(pid_t task)
{
    char path[64], buffer[1024];
    snprintf(path, sizeof path, "/proc/%d/stat", (int)task);
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    if (fd < 0)
        return -1;
    ssize_t length = read(fd, buffer, sizeof buffer - 1);
    close(fd);
    if (length <= 0)
        return -1;
    buffer[length] = '\0';
    /* "pid (comm) state ppid pgrp ...": comm may contain anything, so parse after the last ')'. */
    char *after = strrchr(buffer, ')');
    int ppid = 0, group = 0;
    char state = 0;
    if (!after || sscanf(after + 1, " %c %d %d", &state, &ppid, &group) != 3 || group <= 0)
        return -1;
    return (pid_t)group;
}

static unsigned signal_refusals_logged;

/* 0: let the caller's own syscall continue; otherwise the errno to answer. Landlock's signal
   scope still applies to the continued call, which also covers a target exiting and its pid
   being reused between this check and the continue. */
static int decide_signal(const struct seccomp_notif *request, pid_t group)
{
    int target = (int)(uint32_t)request->data.args[0];
    int process_directed = request->data.nr == __NR_kill || request->data.nr == __NR_rt_sigqueueinfo;
    if (target == -group && process_directed)
        return 0;
    if (target <= 0)
        return process_directed ? EPERM : EINVAL;
    pid_t owner = task_group(target);
    if (owner == group)
        return 0;
    if (owner < 0)
        return ESRCH;
    if (signal_refusals_logged < 32) {
        ++signal_refusals_logged;
        fprintf(stderr, "repair-runner: refused signal to pid %d outside the repair run\n", target);
    }
    return EPERM;
}

static int is_signal_call(int nr)
{
    return nr == __NR_kill || nr == __NR_tgkill || nr == __NR_tkill || nr == __NR_rt_sigqueueinfo
        || nr == __NR_rt_tgsigqueueinfo;
}

static int exit_status(int status)
{
    if (WIFEXITED(status))
        return WEXITSTATUS(status);
    if (WIFSIGNALED(status))
        return 128 + WTERMSIG(status);
    return 78;
}

static int supervise(pid_t child, int pidfd, int listener, unsigned port)
{
    struct pollfd watched[2] = { { .fd = pidfd, .events = POLLIN }, { .fd = listener, .events = POLLIN } };
    for (;;) {
        if (poll(watched, 2, -1) < 0) {
            if (errno == EINTR)
                continue;
            kill(child, SIGKILL);
            fail("Repair supervisor lost its wait");
        }
        if (watched[1].revents & POLLIN) {
            struct seccomp_notif request;
            memset(&request, 0, sizeof request);
            if (ioctl(listener, SECCOMP_IOCTL_NOTIF_RECV, &request) == 0) {
                struct seccomp_notif_resp response = { .id = request.id };
                if (is_signal_call(request.data.nr)) {
                    int error = decide_signal(&request, getpid());
                    if (error)
                        response.error = -error;
                    else
                        response.flags = SECCOMP_USER_NOTIF_FLAG_CONTINUE;
                } else {
                    int error = request.data.nr == __NR_connect ? decide_connect(listener, &request, port) : EPERM;
                    response.error = error ? -error : 0;
                }
                /* ENOENT: the caller was interrupted or killed; nothing to answer. */
                if (ioctl(listener, SECCOMP_IOCTL_NOTIF_SEND, &response) != 0 && errno != ENOENT)
                    fprintf(stderr, "repair-runner: connect gate response failed: %s\n", strerror(errno));
            } else if (errno != EINTR && errno != ENOENT) {
                kill(child, SIGKILL);
                fail("Repair connect gate failed");
            }
        }
        if (watched[0].revents & (POLLIN | POLLHUP) || watched[1].revents & (POLLHUP | POLLERR)) {
            int status = 0;
            pid_t reaped;
            do reaped = waitpid(child, &status, 0);
            while (reaped < 0 && errno == EINTR);
            if (reaped != child)
                fail("Cannot collect the repair program");
            return exit_status(status);
        }
    }
}

/* Tasks (threads included) whose real uid is uid, as far as this pid namespace shows them. */
static rlim_t user_tasks(uid_t uid)
{
    glob_t found;
    rlim_t total = 0;
    if (glob("/proc/[0-9]*/status", GLOB_NOSORT, NULL, &found) != 0)
        return 0;
    for (size_t i = 0; i < found.gl_pathc; ++i) {
        char buffer[4096];
        int fd = open(found.gl_pathv[i], O_RDONLY | O_CLOEXEC);
        if (fd < 0)
            continue;
        ssize_t length = read(fd, buffer, sizeof buffer - 1);
        close(fd);
        if (length <= 0)
            continue;
        buffer[length] = '\0';
        char *uid_line = strstr(buffer, "\nUid:"), *threads = strstr(buffer, "\nThreads:");
        if (uid_line && threads && strtoul(uid_line + 5, NULL, 10) == uid)
            total += strtoul(threads + 9, NULL, 10);
    }
    globfree(&found);
    return total;
}

/*
 * RLIMIT_NPROC is checked at fork/clone against ALL tasks (threads included) of the real uid,
 * not just this run's, so the ceiling must sit above what the app uid already uses. On TrueNAS
 * every app container shares uid 568 and this pid namespace sees only our own container, so the
 * visible count can be far too low: the ceiling is therefore max(8192, visible + 1024). That
 * bounds a fork bomb to a few thousand tasks instead of the kernel-wide pid/threads maximum while
 * leaving a busy shared uid room to work. A pids cgroup would be exact but needs a delegated,
 * writable cgroup, which an unprivileged app container does not have.
 */
#define AS_NPROC_FLOOR 8192
#define AS_NPROC_BUDGET 1024
/*
 * Address space: HotSpot caps its heap reservation at half of RLIMIT_AS and needs ~1 GiB more
 * for compressed class space plus code cache and thread stacks. 8 GiB was verified with OpenJDK
 * 21 at -XX:MaxRAM=64g and 32 CPUs (3-4 GiB heap); 4 GiB failed there with "unable to create
 * native thread".
 */
#define AS_ADDRESS_SPACE (8ULL << 30)

int main(int argc, char **argv)
{
    int forced_abi = 0;
    rlim_t nproc_floor = AS_NPROC_FLOOR, nproc_budget = AS_NPROC_BUDGET;
#ifdef AUTOSOURCARR_TEST
    const char *forced = getenv("AUTOSOURCARR_TEST_FORCE_ABI");
    if (forced)
        forced_abi = atoi(forced);
    /* Lets the check prove the seccomp signal gate on its own, without Landlock's scope. */
    if (getenv("AUTOSOURCARR_TEST_NO_SIGNAL_SCOPE"))
        scoped_rights = 0;
    /* Lets the check prove the gate when a seccomp profile refuses process_vm_readv. */
    if (getenv("AUTOSOURCARR_TEST_PROC_MEM"))
        proc_memory_only = 1;
    /* A small task budget so the check can prove the ceiling without thousands of processes. */
    const char *budget = getenv("AUTOSOURCARR_TEST_NPROC_BUDGET");
    if (budget && atoi(budget) > 0) {
        nproc_floor = 0;
        nproc_budget = (rlim_t)atoi(budget);
    }
#endif
    /* --limits-gate: the app applies CPU/memory limits (cgroup, nice) to this process and then writes one byte to
     * stdin; the runner forks the program only after that byte (or EOF), so the limits cover the program too. */
    int limits_gate = 0;
    if (argc > 1 && strcmp(argv[1], "--limits-gate") == 0) {
        limits_gate = 1;
        argv++;
        argc--;
    }
    if (argc < 5 || strcmp(argv[3], "--") != 0)
        refuse("usage: repair-runner [--limits-gate] <job-dir> <proxy-port> -- <program> [args...]");
    if (geteuid() == 0)
        refuse("The repair runner must not run as root");
    unsigned port = proxy_port(argv[2]);
    char *job = realpath(argv[1], NULL);
    if (!job || strcmp(job, argv[1]) != 0)
        refuse("Repair workspace must be canonical");
    char *leaf = strrchr(job, '/');
    size_t scope = strlen(AS_JOB_SCOPE);
    if (!leaf || !valid_hex(leaf + 1, 32) || (size_t)(leaf + 1 - job) < scope
        || strncmp(leaf + 1 - scope, AS_JOB_SCOPE, scope) != 0 || !plain_path(job))
        refuse("Invalid repair workspace ownership scope");
    struct stat info;
    if (lstat(job, &info) != 0 || !S_ISDIR(info.st_mode)
        || info.st_uid != geteuid() || (info.st_mode & 0077) != 0)
        refuse("Repair workspace must be a private (0700) directory owned by the caller");
    char *program = realpath(argv[4], NULL);
    if (argv[4][0] != '/' || !program)
        refuse("The repair program must be an absolute existing path");
    char *jdk = jdk_root(program);
    const char *roots[] = { "/usr", "/lib", "/lib64", "/bin", "/opt/java", job, jdk, NULL };
    int inside = 0;
    for (size_t i = 0; i < sizeof roots / sizeof roots[0] && roots[i]; ++i)
        if (beneath(program, roots[i]))
            inside = 1;
    if (!inside)
        refuse("The repair program must live inside the sandbox's executable roots");

    pid_t parent_pid = getppid();
    if (setpgid(0, 0) != 0)
        fail("Cannot establish repair process ownership");
    if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0)
        fail("Cannot restrict repair privileges");
    struct __user_cap_header_struct cap_header = { .version = _LINUX_CAPABILITY_VERSION_3, .pid = 0 };
    struct __user_cap_data_struct cap_data[2] = {{0}, {0}};
    if (syscall(SYS_capset, &cap_header, cap_data) != 0)
        fail("Cannot clear repair capabilities");
    /* Credential drops precede setup because credential transitions can clear it. */
    arm_parent(parent_pid);

    landlock_abi = (int)syscall(AS_LL_CREATE, NULL, 0, 1);
    if (forced_abi > 0 && forced_abi < landlock_abi)
        landlock_abi = forced_abi;
    if (landlock_abi < AS_MIN_ABI)
        refuse("Landlock ABI 6 (TCP network rules plus signal and abstract-socket scoping) is required; no isolation fallback is enabled");
    handled_fs = (1ULL << 16) - 1;

    char port_text[8], proxy[48], java_options[PATH_MAX * 2 + 512];
    snprintf(port_text, sizeof port_text, "%u", port);
    snprintf(proxy, sizeof proxy, "http://127.0.0.1:%u", port);
    snprintf(java_options, sizeof java_options,
        "-Dhttp.proxyHost=127.0.0.1 -Dhttp.proxyPort=%u -Dhttps.proxyHost=127.0.0.1 -Dhttps.proxyPort=%u "
        "-Dhttp.nonProxyHosts= -Djava.net.useSystemProxies=false -Duser.home=%s -Djava.io.tmpdir=%s",
        port, port, job, job);
    if (clearenv() != 0 || setenv("LANG", "C.UTF-8", 1) != 0 || setenv("TZ", "UTC", 1) != 0
        || setenv("PATH", "/usr/local/bin:/usr/bin:/bin", 1) != 0
        || setenv("HOME", job, 1) != 0 || setenv("TMPDIR", job, 1) != 0
        || setenv("HTTP_PROXY", proxy, 1) != 0 || setenv("HTTPS_PROXY", proxy, 1) != 0
        || setenv("http_proxy", proxy, 1) != 0 || setenv("https_proxy", proxy, 1) != 0
        || setenv("NO_PROXY", "", 1) != 0 || setenv("no_proxy", "", 1) != 0
        || setenv("AUTOSOURCARR_PROXY_PORT", port_text, 1) != 0
        || setenv("JAVA_TOOL_OPTIONS", java_options, 1) != 0
        || (jdk && setenv("JAVA_HOME", jdk, 1) != 0))
        fail("Cannot isolate repair environment");
    if (chdir(job) != 0)
        fail("Cannot enter the repair workspace");

    java_config_found = glob("/etc/java*", 0, NULL, &java_config) == 0;
    rlim_t tasks = user_tasks(getuid()) + nproc_budget;
    enter_domain(build_ruleset(job, jdk, port, 1));
    if (syscall(__NR_close_range, 3U, ~0U, 0) != 0)
        fail("Cannot close unrelated inherited file descriptors");
    lower_limit(RLIMIT_AS, AS_ADDRESS_SPACE);
    lower_limit(RLIMIT_NPROC, tasks > nproc_floor ? tasks : nproc_floor);
    lower_limit(RLIMIT_NOFILE, 4096);
    lower_limit(RLIMIT_FSIZE, 4ULL << 30);
    lower_limit(RLIMIT_CORE, 0);

    if (limits_gate) {
        char gate;
        ssize_t got;
        do got = read(0, &gate, 1); while (got < 0 && errno == EINTR);
        if (got < 0)
            fail("Cannot read the limits gate");
    }

    int channel[2];
    if (socketpair(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0, channel) != 0)
        fail("Cannot prepare the connect gate");
    pid_t supervisor = getpid();
    uint64_t canary = ((uint64_t)supervisor << 32) ^ (uint64_t)(uintptr_t)job ^ 0x6173726570616972ULL;
    gate_canary = canary;
    pid_t child = fork();
    if (child < 0)
        fail("Cannot start the repair program");
    if (child == 0) {
        close(channel[0]);
        arm_parent(supervisor);
        gate_canary = ~canary;
        enter_domain(build_ruleset(job, jdk, port, 0));
        int listener = restrict_program(getpid(), supervisor);
        send_fd(channel[1], listener);
        close(listener);
        char ready = 0;
        ssize_t got;
        do got = read(channel[1], &ready, 1);
        while (got < 0 && errno == EINTR);
        if (got != 1 || ready != 'G')
            _exit(78);
        close(channel[1]);
        argv[4] = program;
        execv(program, &argv[4]);
        fail("Cannot start the repair program");
    }
    close(channel[1]);
    int pidfd = (int)syscall(SYS_pidfd_open, child, 0);
    int listener = receive_fd(channel[0]);
    /* The program waits for 'G' with its canary set: reading it back proves the gate can inspect
       connect() arguments (ptrace access to our own child; no capability involved). */
    uint64_t seen = 0;
    if (pidfd < 0 || listener < 0
        || read_program(child, (uint64_t)(uintptr_t)&gate_canary, &seen, sizeof seen) != 0 || seen != ~canary) {
        kill(child, SIGKILL);
        waitpid(child, NULL, 0);
        refuse("The connect gate (seccomp user notification, pidfd_open, reading the repair program's memory) is unavailable; no isolation fallback is enabled");
    }
    restrict_supervisor();
    if (getppid() != parent_pid) {
        kill(child, SIGKILL);
        refuse("Repair parent changed during setup");
    }
    fprintf(stderr, "AUTOSOURCARR_RUNNER_V1 %s {\"pid\":%ld,\"uid\":%ld,\"ppid\":%ld,\"pdeathsig\":%d,\"landlock\":%d,\"nnp\":1,\"seccomp\":2,\"netgate\":1,\"proxy\":%u,\"scoped\":%d}\n",
        leaf + 1, (long)getpid(), (long)geteuid(), (long)parent_pid, SIGKILL, landlock_abi, port, (int)scoped_rights);
    fflush(stderr);
    char go = 'G';
    if (write(channel[0], &go, 1) != 1) {
        kill(child, SIGKILL);
        fail("Cannot release the repair program");
    }
    close(channel[0]);
    return supervise(child, pidfd, listener, port);
}
