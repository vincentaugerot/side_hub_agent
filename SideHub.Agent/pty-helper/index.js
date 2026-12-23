import * as pty from 'node-pty';
import * as readline from 'readline';
import { execFileSync } from 'child_process';
import { readFileSync, readdirSync } from 'fs';
import { basename } from 'path';

let ptyProcess = null;
let ptyShell = null;
let stopping = false;

// Daemon environment variables passed through to PTY sessions. Everything else is dropped:
// the daemon may have been started from a shell holding secrets (API keys, cloud credentials,
// tokens) that the terminal must not inherit. What the shell needs beyond this list comes from
// the user's own profile (login shell / rcfile) or from the agent (config.env).
// Names are compared in upper case (Windows environment names are case-insensitive).
const ALLOWED_ENV_NAMES = new Set([
  // Identity, paths, locale
  'HOME', 'USER', 'LOGNAME', 'SHELL', 'PATH', 'LANG', 'LANGUAGE', 'TZ', 'TMPDIR', 'EDITOR', 'VISUAL', 'PAGER',
  // Session plumbing (sockets, not secrets)
  'SSH_AUTH_SOCK', 'DBUS_SESSION_BUS_ADDRESS', 'WSL_DISTRO_NAME', 'WSL_INTEROP',
  // Network proxies, needed by the CLIs behind a corporate proxy
  'HTTP_PROXY', 'HTTPS_PROXY', 'NO_PROXY', 'ALL_PROXY',
  // Toolchain locations
  'NVM_DIR', 'NVM_BIN', 'NVM_INC', 'VOLTA_HOME', 'PNPM_HOME', 'BUN_INSTALL',
  'DOTNET_ROOT', 'JAVA_HOME', 'GOPATH', 'GOROOT', 'CARGO_HOME', 'RUSTUP_HOME',
  'HOMEBREW_PREFIX', 'HOMEBREW_CELLAR', 'HOMEBREW_REPOSITORY',
  // CLI configuration directories
  'CLAUDE_CONFIG_DIR', 'CODEX_HOME',
  // Windows system variables
  'SYSTEMROOT', 'SYSTEMDRIVE', 'WINDIR', 'COMSPEC', 'PATHEXT', 'OS', 'TEMP', 'TMP',
  'USERNAME', 'USERDOMAIN', 'USERPROFILE', 'HOMEDRIVE', 'HOMEPATH', 'COMPUTERNAME',
  'APPDATA', 'LOCALAPPDATA', 'PROGRAMDATA', 'PROGRAMFILES', 'PROGRAMFILES(X86)', 'PROGRAMW6432',
  'COMMONPROGRAMFILES', 'COMMONPROGRAMFILES(X86)', 'PUBLIC',
  'PROCESSOR_ARCHITECTURE', 'NUMBER_OF_PROCESSORS',
]);
const ALLOWED_ENV_PREFIXES = ['LC_', 'XDG_'];

function filterDaemonEnv(env) {
  const filtered = {};
  for (const [key, value] of Object.entries(env)) {
    const name = key.toUpperCase();
    if (ALLOWED_ENV_NAMES.has(name) || ALLOWED_ENV_PREFIXES.some(prefix => name.startsWith(prefix))) {
      filtered[key] = value;
    }
  }
  return filtered;
}

const rl = readline.createInterface({
  input: process.stdin,
  output: process.stdout,
  terminal: false
});

function send(msg) {
  console.log(JSON.stringify(msg));
}

function handleMessage(line) {
  try {
    const msg = JSON.parse(line);

    switch (msg.type) {
      case 'start':
        startPty(msg);
        break;
      case 'input':
        if (ptyProcess) {
          ptyProcess.write(msg.data);
          // Enter starts (or ends) a command: say it before the next output
          if (msg.data.includes('\r')) scheduleForegroundCheck();
        }
        break;
      case 'resize':
        if (ptyProcess) {
          ptyProcess.resize(msg.cols, msg.rows);
        }
        break;
      case 'stop':
        stopAndExit();
        break;
      case 'ping':
        send({ type: 'pong', id: msg.id, ptyRunning: ptyProcess !== null });
        break;
    }
  } catch (e) {
    send({ type: 'error', message: e.message });
  }
}

function startPty(config) {
  if (ptyProcess) {
    send({ type: 'error', message: 'PTY already running' });
    return;
  }

  const shell = config.shell || process.env.SHELL || '/bin/bash';
  const cwd = config.cwd || process.cwd();
  const cols = config.cols || 80;
  const rows = config.rows || 24;
  const extraEnv = config.env || {};

  const env = {
    ...filterDaemonEnv(process.env),
    TERM: 'xterm-256color',
    COLORTERM: 'truecolor',
    COLUMNS: String(cols),
    LINES: String(rows),
    ...extraEnv
  };

  // Default to a login shell so .profile / .bashrc run. When the agent
  // provided a SideHub rcfile (only meaningful for bash), invoke bash as an
  // interactive non-login shell with --rcfile pointing at that file: our
  // rcfile manually re-sources the standard init files and then re-prepends
  // the cli-wrappers dir to PATH so user PATH overrides can't shadow it.
  let shellArgs = ['-l'];
  const sidehubBashrc = env.SIDEHUB_BASHRC;
  const isBash = /(^|\/)bash$/.test(shell);
  if (isBash && sidehubBashrc) {
    shellArgs = ['--rcfile', sidehubBashrc, '-i'];
  }
  if (process.platform === 'win32') {
    shellArgs = windowsShellArgs(shell);
  }
  if (config.args) shellArgs = config.args;

  try {
    ptyProcess = pty.spawn(shell, shellArgs, {
      name: 'xterm-256color',
      cols: cols,
      rows: rows,
      cwd: cwd,
      env: env
    });

    ptyShell = shell;

    ptyProcess.onData((data) => {
      // Nobody reads any more once stopping: a full pipe would block the helper before it ends the terminal
      if (stopping) return;
      send({ type: 'output', data: data });
      scheduleForegroundCheck();
    });

    ptyProcess.onExit(({ exitCode, signal }) => {
      send({ type: 'exit', exitCode: exitCode, signal: signal });
      ptyProcess = null;
      stopForegroundWatch();
    });

    // A sandbox's docker client: what runs in its terminal is in the container
    if (!config.args) startForegroundWatch();

    send({ type: 'started', shell: shell, pid: ptyProcess.pid });
  } catch (e) {
    send({ type: 'error', message: e.message });
  }
}

// ConPTY consoles start on the OEM code page (437, 850…): a CLI writing UTF-8 bytes to the
// console (Copilot's box drawing, spinners) comes out as "Γöé". The shell switches its console
// to UTF-8 (65001) first; the CLIs launched in it share that console.
function windowsShellArgs(shell) {
  const name = shell.split(/[\\/]/).pop().toLowerCase();
  if (name === 'cmd.exe' || name === 'cmd') {
    return ['/K', 'chcp 65001 >nul'];
  }
  if (['powershell.exe', 'powershell', 'pwsh.exe', 'pwsh'].includes(name)) {
    return ['-NoLogo', '-NoExit', '-Command',
      '[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = New-Object System.Text.UTF8Encoding $false'];
  }
  return [];
}

// Closing the terminal only sends SIGHUP to the shell: a CLI ends on its own time, or never, and then keeps its
// memory for weeks with no terminal. What still runs after STOP_GRACE_MS is killed. The agent waits for the helper
// (NodePtyExecutor.StopPatience, longer than this) and reads the CLI's final usage 2 s after the stop.
const STOP_GRACE_MS = 1500;
const STOP_POLL_MS = 50;

async function stopAndExit() {
  if (stopping) return;
  stopping = true;
  stopForegroundWatch();
  if (ptyProcess) {
    // Read before the shell dies: the terminal's foreground group is not known afterwards
    let groups = process.platform === 'win32' ? [] : terminalGroups(ptyProcess.pid);
    try { ptyProcess.kill(); } catch { /* already gone */ }
    // A suspended process (Ctrl+Z) only handles its SIGHUP once continued
    for (const group of groups) {
      signalGroup(group, 'SIGHUP');
      signalGroup(group, 'SIGCONT');
    }
    const deadline = Date.now() + STOP_GRACE_MS;
    while ((groups = groups.filter(group => signalGroup(group, 0))).length > 0 && Date.now() < deadline) {
      await new Promise(resolve => setTimeout(resolve, STOP_POLL_MS));
    }
    for (const group of groups) signalGroup(group, 'SIGKILL');
  }
  process.exit(0);
}

/** Whether the group still exists (a signal of 0 only asks). */
function signalGroup(group, signal) {
  try {
    process.kill(-group, signal);
    return true;
  } catch (e) {
    return e.code === 'EPERM';
  }
}

/**
 * The process groups that end with the terminal: the shell's, the foreground one and the suspended ones. A command
 * left running in the background (`server &`) is not one of them: it gets what the shell does with it, as before.
 */
function terminalGroups(shellPid) {
  const groups = new Set([shellPid]);
  try {
    const processes = process.platform === 'linux' ? linuxProcesses() : psProcesses();
    const shell = processes.find(p => p.pid === shellPid);
    if (!shell) return [...groups];
    for (const p of processes) {
      if (p.terminal === shell.terminal && p.group > 1 && (p.group === shell.foreground || p.state === 'T')) {
        groups.add(p.group);
      }
    }
  } catch {
    // Processes not readable: the shell alone, as closing a terminal does
  }
  return [...groups];
}

function linuxProcesses() {
  const processes = [];
  for (const entry of readdirSync('/proc')) {
    if (!/^\d+$/.test(entry)) continue;
    try {
      const stat = readFileSync(`/proc/${entry}/stat`, 'utf8');
      // After the name in parentheses: state ppid pgrp session tty_nr tpgid
      const [state, , group, , terminal, foreground] = stat.slice(stat.lastIndexOf(')') + 2).split(' ');
      processes.push({ pid: Number(entry), state, group: Number(group), terminal, foreground: Number(foreground) });
    } catch { /* ended meanwhile */ }
  }
  return processes;
}

function psProcesses() {
  const table = execFileSync('/bin/ps', ['-A', '-o', 'pid=,pgid=,tpgid=,stat=,tty='], { encoding: 'utf8', timeout: 1000 });
  return table.trim().split('\n').map(line => {
    const [pid, group, foreground, stat, terminal] = line.trim().split(/\s+/);
    return { pid: Number(pid), group: Number(group), foreground: Number(foreground), state: stat[0], terminal };
  });
}

// What runs in the foreground of the terminal: null while the shell waits at its prompt, else the name of the
// program it runs (`sleep`, `npm`, `claude`), never its arguments (they can hold a secret). The agent keeps the
// backend told, so closing a tab asks first while a command still runs. Checked shortly after each output or
// Enter (a command starts or ends with some) and every FOREGROUND_POLL_MS; sent only when it changed.
// Unknown on Windows (ConPTY has no foreground process group): nothing is sent there.
const FOREGROUND_POLL_MS = 2000;
const FOREGROUND_SETTLE_MS = 200;
const MAX_PROCESS_NAME_LENGTH = 64;
let foregroundTimer = null;
let foregroundPoll = null;
let lastForeground; // undefined: nothing sent yet

function startForegroundWatch() {
  if (process.platform === 'win32') return;
  lastForeground = undefined;
  foregroundPoll = setInterval(checkForeground, FOREGROUND_POLL_MS);
  scheduleForegroundCheck();
}

function stopForegroundWatch() {
  clearInterval(foregroundPoll);
  clearTimeout(foregroundTimer);
  foregroundPoll = null;
  foregroundTimer = null;
}

function scheduleForegroundCheck() {
  if (!foregroundPoll || foregroundTimer) return;
  foregroundTimer = setTimeout(() => {
    foregroundTimer = null;
    checkForeground();
  }, FOREGROUND_SETTLE_MS);
}

function checkForeground() {
  if (!ptyProcess) return;
  const current = readForeground();
  if (current === undefined || current === lastForeground) return;
  lastForeground = current;
  send({ type: 'foreground', process: current });
}

/** null: the shell is at its prompt; a name: the program in the foreground; undefined: not known. */
function readForeground() {
  try {
    if (process.platform === 'linux') {
      // Field 8 of /proc/<shell>/stat is the terminal's foreground process group (after the name in parentheses)
      const stat = readFileSync(`/proc/${ptyProcess.pid}/stat`, 'utf8');
      const tpgid = Number(stat.slice(stat.lastIndexOf(')') + 2).split(' ')[5]);
      if (!(tpgid > 0)) return undefined;
      if (tpgid === ptyProcess.pid) return null;
      return processName(readFileSync(`/proc/${tpgid}/comm`, 'utf8'));
    }
    // macOS: node-pty names the foreground process group's leader
    const name = ptyProcess.process;
    if (!name) return undefined;
    return basename(name) === basename(ptyShell) ? null : processName(name);
  } catch {
    // The group ended between the two reads, or /proc is not readable: the next check tells
    return undefined;
  }
}

function processName(raw) {
  // A program can rename itself with its arguments (`npm run build`): only the first word is kept
  const name = basename(String(raw).trim().split(/\s+/)[0] || '').replace(/[\x00-\x1f\x7f]/g, '');
  return name ? name.slice(0, MAX_PROCESS_NAME_LENGTH) : undefined;
}

rl.on('line', handleMessage);

// The agent is gone (stopped, crashed): its terminals end too. Nothing reads what the helper writes any more.
process.stdout.on('error', () => {});
rl.on('close', stopAndExit);

// Signal ready
send({ type: 'ready' });
