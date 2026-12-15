# net.sh — bounded, retried network calls for the release scripts (promote.sh, pr-merge-on-green.sh; audit C5).
#
# A stalled SSH push once hung promote.sh for ~20 minutes, and a GitHub 502 made pr-merge-on-green.sh report a
# failed merge that had in fact gone through. Every git/gh network call in those scripts goes through here:
#
#   run_bounded <secs> <cmd…>       run a command (a binary, not a shell function) with a hard deadline: on timeout
#                                   its whole process group (git + its ssh child) gets TERM, then KILL → exit 124.
#                                   macOS has no `timeout`; perl ships with macOS and every Linux runner.
#   net_retry <label> <cmd…>        run_bounded with NET_TIMEOUT, up to NET_TRIES attempts, back-off n×NET_BACKOFF s.
#                                   For idempotent calls only (git fetch). Pushes re-check the remote between
#                                   attempts themselves (promote.sh push_stage) — never blind-retry a push.
#   gh_retry <gh args…>             gh with GH_TIMEOUT per attempt and NET_TRIES attempts; stdout only from the
#                                   attempt that SUCCEEDED (gh prints API error JSON to stdout on failure).
#   net_git_env                     exports the git/ssh settings below (a caller-set GIT_SSH_COMMAND wins).
#
# Env (defaults): NET_TIMEOUT=120 (git, s) · GH_TIMEOUT=60 (s) · NET_TRIES=3 · NET_BACKOFF=5 (s)
# bash 3.2 compatible (macOS /bin/bash).

NET_TIMEOUT="${NET_TIMEOUT:-120}"
GH_TIMEOUT="${GH_TIMEOUT:-60}"
NET_TRIES="${NET_TRIES:-3}"
NET_BACKOFF="${NET_BACKOFF:-5}"

# Never prompt (a prompt in a background job is a hang), fail fast on a dead TCP connection, and keep an idle SSH
# connection alive while the local pre-push hook runs (SSH pushes used to drop during the dotnet-format hook).
net_git_env() {
  export GIT_TERMINAL_PROMPT=0 GH_PROMPT_DISABLED=1
  export GIT_SSH_COMMAND="${GIT_SSH_COMMAND:-ssh -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=4 -o BatchMode=yes}"
  # HTTPS remotes: abort a transfer that stays below 1 KB/s for 30 s.
  export GIT_HTTP_LOW_SPEED_LIMIT="${GIT_HTTP_LOW_SPEED_LIMIT:-1000}" GIT_HTTP_LOW_SPEED_TIME="${GIT_HTTP_LOW_SPEED_TIME:-30}"
}

run_bounded() {
  local secs="$1"; shift
  perl -e '
    use POSIX ();
    my $t = shift @ARGV;
    my $pid = fork;
    die "run_bounded: fork failed: $!\n" unless defined $pid;
    if ($pid == 0) {
      setpgrp(0, 0);                      # own process group: the watchdog kills git AND its ssh/https helpers
      exec { $ARGV[0] } @ARGV;
      print STDERR "run_bounded: cannot run $ARGV[0]: $!\n";
      POSIX::_exit(127);
    }
    eval { POSIX::setpgid($pid, $pid) };  # close the race with the child setpgrp
    my $stop = sub { my ($code, $why) = @_;
      kill "TERM", -$pid; my $w = 0;
      while ($w++ < 20 && waitpid($pid, POSIX::WNOHANG()) == 0) { select(undef, undef, undef, 0.1) }
      kill "KILL", -$pid; waitpid($pid, 0);
      print STDERR "run_bounded: $why: @ARGV\n" if $why;
      exit $code; };
    $SIG{ALRM} = sub { $stop->(124, "timed out after ${t}s") };
    $SIG{INT}  = sub { $stop->(130, "") };
    $SIG{TERM} = sub { $stop->(143, "") };
    alarm $t;
    waitpid($pid, 0);
    my $s = $?;
    alarm 0;
    exit($s & 127 ? 128 + ($s & 127) : $s >> 8);
  ' "$secs" "$@"
}

net_retry() {
  local label="$1"; shift
  local n=1 rc
  while :; do
    rc=0; run_bounded "$NET_TIMEOUT" "$@" || rc=$?
    if (( rc == 0 )); then return 0; fi
    if (( n >= NET_TRIES )); then
      echo "$label: failed after $n attempt(s) (exit $rc$( (( rc == 124 )) && echo ', timed out'))" >&2
      return "$rc"
    fi
    echo "$label: attempt $n/$NET_TRIES failed (exit $rc$( (( rc == 124 )) && echo ', timed out')) — retrying in $(( n * NET_BACKOFF ))s" >&2
    sleep $(( n * NET_BACKOFF )); n=$(( n + 1 ))
  done
}

gh_retry() {
  local n=1 rc out
  while :; do
    rc=0; out="$(run_bounded "$GH_TIMEOUT" gh "$@")" || rc=$?
    if (( rc == 0 )); then
      if [[ -n "$out" ]]; then printf '%s\n' "$out"; fi
      return 0
    fi
    if (( n >= NET_TRIES )); then
      echo "gh $1 $2: failed after $n attempt(s) (exit $rc)" >&2
      return "$rc"
    fi
    echo "gh $1 $2: attempt $n/$NET_TRIES failed (exit $rc) — retrying in $(( n * NET_BACKOFF ))s" >&2
    sleep $(( n * NET_BACKOFF )); n=$(( n + 1 ))
  done
}
