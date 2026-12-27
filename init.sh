#!/bin/bash
# Turns the NETrock template into your own project. Run ./init.sh --help for
# the options, exit codes and examples. A successful run deletes this script.

# POSIX-only guard: dash, zsh and other shells run this line before they reach
# any bash syntax below, so `sh init.sh` gets a clear message instead of a
# parse error. bash started as `sh` runs in POSIX mode, which rejects process
# substitution on bash 3.2, so switch that mode off before the rest is parsed.
if [ -z "${BASH_VERSION:-}" ]; then
    echo 'init.sh needs bash: run ./init.sh or bash init.sh' >&2
    exit 2
fi
set +o posix

set -u

# ---------------------------------------------------------------------------
# Data (same order as the specification; init.ps1 mirrors it)
# ---------------------------------------------------------------------------

init_data() {
    DEFAULT_PORT=13000
    DEFAULT_EMAIL='superuser@test.com'
    DEFAULT_PASSWORD='Superuser123!'
    MAX_NAME_LENGTH=32
    RESERVED_NAMES=(Program Result Task Guid Options Serilog)
    MIN_NODE_MAJOR=26

    UPPER_CHARS='ABCDEFGHIJKLMNOPQRSTUVWXYZ'
    LOWER_CHARS='abcdefghijklmnopqrstuvwxyz'
    DIGIT_CHARS='0123456789'
    ALNUM_CHARS="${UPPER_CHARS}${LOWER_CHARS}${DIGIT_CHARS}"
    NAME_RE="^[${UPPER_CHARS}][${ALNUM_CHARS}]*\$"
    PORT_RE='^[123456789][0123456789]*$'
    EMAIL_RE="^[${ALNUM_CHARS}._+-]+@[${ALNUM_CHARS}._+-]+\$"

    # Content scan (9.1): pruned at any depth, skipped files and extensions.
    PRUNE_NAMES=(.git bin obj node_modules)
    SKIP_FILES=(init.sh init.ps1)
    SKIP_EXTENSIONS=(png jpg jpeg gif ico webp woff woff2 ttf otf pdf zip)

    # Step 12 (10.1). A trailing slash marks a directory. Mirrored by the
    # template-identity job in .github/workflows/init-scripts.yml.
    CLEANUP_PATHS=(init.sh init.ps1 .init/ docs/initialization.md 'docs/sessions/2*.md'
        docs/sessions/assets/ .claude/skills/init-verify/ .github/workflows/claude.yml
        .github/workflows/claude-code-review.yml .github/workflows/init-scripts.yml)
    REQUIRED_CLEANUP=' init.sh init.ps1 .init/ '

    OVERLAY_DIR='.init/overlay'
    REMOVE_LIST='.init/remove.txt'

    NL=$'\n'
    TAB=$'\t'
    CR=$'\r'
    ESC=$'\033'
}

# Step titles (1.2). Sets STEP_TITLE.
set_step_title() {
    case $1 in
        1) STEP_TITLE='Creating a git baseline commit' ;;
        2) STEP_TITLE='Replacing template identity files' ;;
        3) STEP_TITLE="Renaming MyProject to $NAME" ;;
        4) STEP_TITLE='Configuring ports, slug and secrets' ;;
        5) STEP_TITLE='Seeding the dev superuser' ;;
        6) STEP_TITLE='Restoring .NET tools' ;;
        7) STEP_TITLE='Restoring packages' ;;
        8)
            if [ "$NO_BUILD" = 1 ]; then
                STEP_TITLE='Building the solution (Release, needed for the migration)'
            else
                STEP_TITLE='Building the solution (Release)'
            fi
            ;;
        9) STEP_TITLE='Creating the initial migration' ;;
        10) STEP_TITLE='Running the tests' ;;
        11) STEP_TITLE='Verifying the result' ;;
        12) STEP_TITLE='Removing template files' ;;
        13) STEP_TITLE='Committing' ;;
    esac
}

init_state() {
    NAME=''
    NAME_GIVEN=0
    NAME_LOWER=''
    SLUG=''
    PORT="$DEFAULT_PORT"
    PORT_GIVEN=0
    EMAIL="$DEFAULT_EMAIL"
    EMAIL_GIVEN=0
    PASSWORD="$DEFAULT_PASSWORD"
    PASSWORD_SOURCE='default'
    WORKSPACES='single'
    WORKSPACES_GIVEN=0
    YES=0
    DRY_RUN=0
    NO_MIGRATION=0
    NO_BUILD=0
    NO_COMMIT=0
    NO_ASPIRE=0
    KEEP=0

    INTERACTIVE=0
    FANCY=0
    ASPIRE_OFFER=0

    REPO=''
    PHASE='pre'
    OUTCOME=''
    LOG=''
    LOG_DIR=''
    CLAIM_ERR=''
    PRIV_DIR=''
    CAP_FILE=''
    IGNORE_GIT_DIR=''
    CHILD_PID=''
    PREFLIGHT_LOG=''
    CROSSES=0

    REPO_STATE=''
    START_SHA=''
    BRANCH=''
    CREATED_REPO=0
    BASELINE_SHA=''
    COMMIT_SHA=''
    DOTNET_RAN=0

    STEP_IDS=()
    SKIPPED=()
    STEP_COUNT=0
    CUR_STEP=0
    CUR_K=0
    STEP_TITLE=''
    CUR_TITLE=''
    STEP_START=0
    EXEC_START=0
    COMPLETED=()
    PROBLEMS=()
    STEP_WARNINGS=()
    LAST_COMMAND=''
    LAST_TAIL=''

    RENAME_OLD=()
    RENAME_NEW=()
    SCAN_FILES=()
    SEEDED_FILES=()
    JSON_EMAIL=''
    JSON_PASSWORD=''
    LEFTOVERS=()
    ROLLBACK_OK=0
}

# ---------------------------------------------------------------------------
# Output
# ---------------------------------------------------------------------------

setup_output() {
    C_GREEN=''
    C_RED=''
    C_YELLOW=''
    C_DIM=''
    C_BOLD=''
    C_RESET=''
    if [ -t 1 ] && [ -z "${NO_COLOR:-}" ] && [ -z "${CI:-}" ] && [ "${TERM:-}" != dumb ]; then
        FANCY=1
        C_GREEN="${ESC}[32m"
        C_RED="${ESC}[31m"
        C_YELLOW="${ESC}[33m"
        C_DIM="${ESC}[2m"
        C_BOLD="${ESC}[1m"
        C_RESET="${ESC}[0m"
    fi
    case "${LC_ALL:-${LC_CTYPE:-${LANG:-}}}" in
        *UTF-8* | *utf-8* | *UTF8* | *utf8*)
            GLYPH_OK=$(printf '\342\234\223')
            GLYPH_X=$(printf '\342\234\227')
            GLYPH_WARN=$(printf '\342\232\240')
            ;;
        *)
            GLYPH_OK='+'
            GLYPH_X='x'
            GLYPH_WARN='!'
            ;;
    esac
}

out() {
    printf '%s\n' "$1"
}

heading() {
    printf '%s%s%s\n' "$C_BOLD" "$1" "$C_RESET"
    if [ "$PHASE" = pre ]; then
        PREFLIGHT_LOG="${PREFLIGHT_LOG}$1${NL}"
    fi
}

glyph_for() {
    case $1 in
        ok) GLYPH="$GLYPH_OK" GLYPH_COLOR="$C_GREEN" ;;
        x) GLYPH="$GLYPH_X" GLYPH_COLOR="$C_RED" ;;
        *) GLYPH="$GLYPH_WARN" GLYPH_COLOR="$C_YELLOW" ;;
    esac
}

# A preflight row. The optional third argument replaces the text in the log.
row() {
    local text=$2
    local logtext=${3:-$2}
    glyph_for "$1"
    [ "$1" = x ] && CROSSES=$((CROSSES + 1))
    printf '  %s%s%s %s\n' "$GLYPH_COLOR" "$GLYPH" "$C_RESET" "$text"
    PREFLIGHT_LOG="${PREFLIGHT_LOG}  $GLYPH $logtext${NL}"
}

hint() {
    printf '      %s%s%s\n' "$C_DIM" "$1" "$C_RESET"
    PREFLIGHT_LOG="${PREFLIGHT_LOG}      $1${NL}"
}

# A glyph line outside preflight: glyph_line <kind> <text> [indent]
glyph_line() {
    glyph_for "$1"
    printf '%s%s%s%s %s\n' "${3:-}" "$GLYPH_COLOR" "$GLYPH" "$C_RESET" "$2"
}

log_line() {
    if [ -n "$LOG" ]; then
        printf '%s\n' "$1" >>"$LOG" 2>/dev/null
    fi
}

timestamp() {
    date '+%Y-%m-%dT%H:%M:%S%z'
}

# Sets DUR to "4s" or "1m 5s".
fmt_duration() {
    if [ "$1" -lt 60 ]; then
        DUR="${1}s"
    else
        DUR="$(($1 / 60))m $(($1 % 60))s"
    fi
}

# Prints "  Label       item, item, ..." wrapped at 100 columns with a
# 14-column continuation indent.
print_list_field() {
    local label=$1
    shift
    local pad line item sep=''
    printf -v pad '  %-12s' "$label"
    line=$pad
    for item in "$@"; do
        if [ -n "$sep" ] && [ $((${#line} + ${#item} + 2)) -gt 100 ]; then
            out "$line,"
            line="              $item"
        else
            line="$line$sep$item"
        fi
        sep=', '
    done
    out "$line"
}

field() {
    local pad
    printf -v pad '  %-12s' "$1"
    out "$pad$2"
}

# ---------------------------------------------------------------------------
# Exit handling
# ---------------------------------------------------------------------------

remove_temp_files() {
    if [ -n "$CAP_FILE" ]; then
        rm -f -- "$CAP_FILE"
        CAP_FILE=''
    fi
    if [ -n "$PRIV_DIR" ] && [ -d "$PRIV_DIR" ]; then
        rm -rf -- "$PRIV_DIR"
    fi
    PRIV_DIR=''
    if [ -n "$IGNORE_GIT_DIR" ] && [ -d "$IGNORE_GIT_DIR" ]; then
        rm -rf -- "$IGNORE_GIT_DIR"
    fi
    IGNORE_GIT_DIR=''
}

finish() {
    OUTCOME=$1
    case $1 in
        0) log_line 'result: success' ;;
        130) log_line 'result: interrupted' ;;
        *) log_line "result: failed (exit $1)" ;;
    esac
    remove_temp_files
    exit "$1"
}

usage_error() {
    out "$1"
    out 'Run ./init.sh --help for usage.'
    finish 2
}

on_exit() {
    local status=$?
    if [ -z "$OUTCOME" ]; then
        case $PHASE in
            exec)
                out ''
                out "Internal error: the script stopped unexpectedly during [$CUR_K/$STEP_COUNT] $CUR_TITLE (exit status $status)."
                log_line "internal error: unexpected exit $status"
                if [ "$CUR_STEP" = 1 ]; then
                    baseline_failed 1
                fi
                handle_failure 1
                ;;
            commit)
                out ''
                out "Internal error: the script stopped unexpectedly while committing (exit status $status)."
                print_commit_failure
                finish 1
                ;;
        esac
    fi
    remove_temp_files
}

on_signal() {
    case $PHASE in
        aspire)
            return 0
            ;;
        done)
            printf '\n'
            finish 130
            ;;
        exec)
            trap '' INT TERM HUP
            printf '\n'
            if [ "$CUR_STEP" = 0 ]; then
                out 'Interrupted. Nothing was changed.'
                finish 130
            fi
            out "Interrupted during [$CUR_K/$STEP_COUNT] $CUR_TITLE."
            log_line "interrupted during [$CUR_K/$STEP_COUNT] $CUR_TITLE"
            terminate_child
            if [ "$CUR_STEP" = 1 ]; then
                baseline_failed 130
            fi
            handle_failure 130
            ;;
        commit)
            trap '' INT TERM HUP
            printf '\n'
            out "Interrupted during [$CUR_K/$STEP_COUNT] $CUR_TITLE."
            log_line 'interrupted during the commit'
            terminate_child
            print_commit_failure
            finish 130
            ;;
        *)
            printf '\n'
            out 'Interrupted. Nothing was changed.'
            finish 130
            ;;
    esac
}

# ---------------------------------------------------------------------------
# Arguments and modes
# ---------------------------------------------------------------------------

print_help() {
    printf '%s\n' \
        'Usage: ./init.sh [options]' \
        '' \
        'Turns the NETrock template into your own project: renames MyProject,' \
        'sets ports and secrets, seeds a dev superuser, builds, creates the initial' \
        'migration, runs the tests and commits the result. If a step fails, the' \
        'project is rolled back to exactly how it was before.' \
        '' \
        'Options:' \
        '  -n, --name <Name>     Project name in PascalCase, e.g. Acme (prompted if omitted)' \
        '  -p, --port <port>     Base port 1024-65525 (default 13000); uses base to base+10:' \
        '                        frontend +0, Aspire dashboard +1, API +2, pgAdmin +3,' \
        '                        Postgres +4, RustFS +5, RustFS console +6,' \
        '                        MailPit SMTP +7, MailPit +8, Aspire OTLP +9,' \
        '                        Aspire resource service +10' \
        '  -e, --email <email>   Dev superuser email (default superuser@test.com)' \
        '      --password <pw>   Dev superuser password (default Superuser123!)' \
        '                        Prefer the NETROCK_INIT_PASSWORD environment variable' \
        '      --multitenancy    Start with multiple workspaces (default: single workspace)' \
        '  -y, --yes             No prompts: use flags and defaults (requires --name)' \
        '      --dry-run         Check prerequisites and show the plan; change nothing' \
        '      --no-migration    Do not create the initial database migration' \
        '      --no-build        Do not run the tests (the build still runs for the migration)' \
        '      --no-commit       Leave the changes uncommitted' \
        '      --no-aspire       Do not offer to start the app at the end' \
        '      --keep-on-failure On failure, keep the half-initialized tree instead of rolling back' \
        '  -h, --help            Show this help' \
        '' \
        'Environment:' \
        '  NETROCK_INIT_PASSWORD Dev superuser password (--password wins)' \
        '  NO_COLOR, CI          Plain output: no colors, no live timers' \
        '' \
        'Exit codes:' \
        '  0 success, 1 internal error, 2 usage error, 3 preflight failed,' \
        '  4 aborted, 5 file changes failed, 6 restore failed, 7 build failed,' \
        '  8 migration failed, 9 tests failed, 10 placeholders remain,' \
        '  11 git commit failed, 130 interrupted' \
        '' \
        'Examples:' \
        '  ./init.sh' \
        '  ./init.sh --name Acme --yes' \
        '  ./init.sh --name Acme --port 14000 --dry-run' \
        '  ./init.sh --name Acme --port 14000 --multitenancy --yes' \
        "  NETROCK_INIT_PASSWORD='Str0ng-dev-pass' ./init.sh -n Acme -y"
}

parse_args() {
    local arg flag value
    for arg in "$@"; do
        case $arg in
            -h | --help)
                print_help
                finish 0
                ;;
        esac
    done

    while [ $# -gt 0 ]; do
        arg=$1
        shift
        case $arg in
            --name=* | --port=* | --email=* | --password=*)
                flag=${arg%%=*}
                value=${arg#*=}
                ;;
            -n | --name | -p | --port | -e | --email | --password)
                flag=$arg
                if [ $# -eq 0 ]; then
                    out "Option $arg needs a value."
                    finish 2
                fi
                value=$1
                shift
                case $flag:$value in
                    --password:*) ;;
                    *:-*)
                        out "Option $arg needs a value."
                        finish 2
                        ;;
                esac
                ;;
            --multitenancy) WORKSPACES='multiple'; WORKSPACES_GIVEN=1; continue ;;
            -y | --yes) YES=1; continue ;;
            --dry-run) DRY_RUN=1; continue ;;
            --no-migration) NO_MIGRATION=1; continue ;;
            --no-build) NO_BUILD=1; continue ;;
            --no-commit) NO_COMMIT=1; continue ;;
            --no-aspire) NO_ASPIRE=1; continue ;;
            --keep-on-failure) KEEP=1; continue ;;
            -*)
                # Cut at '=' or ':' before echoing: the value may be a password.
                flag=${arg%%=*}
                flag=${flag%%:*}
                out "Unknown option: $flag"
                out 'Run ./init.sh --help for usage.'
                finish 2
                ;;
            *)
                out "Unexpected argument: $arg (did you mean --name $arg?)"
                finish 2
                ;;
        esac
        case $flag in
            -n | --name) NAME=$value; NAME_GIVEN=1 ;;
            -p | --port) PORT=$value; PORT_GIVEN=1 ;;
            -e | --email) EMAIL=$value; EMAIL_GIVEN=1 ;;
            --password) PASSWORD=$value; PASSWORD_SOURCE='flag' ;;
        esac
    done

    if [ "$PASSWORD_SOURCE" = default ] && [ -n "${NETROCK_INIT_PASSWORD:-}" ]; then
        PASSWORD=$NETROCK_INIT_PASSWORD
        PASSWORD_SOURCE='env'
    fi
}

validate_flag_values() {
    if [ "$NAME_GIVEN" = 1 ] && ! validate_name "$NAME"; then
        usage_error "Invalid --name: $VALID_MSG"
    fi
    if [ "$PORT_GIVEN" = 1 ] && ! validate_port "$PORT"; then
        usage_error "Invalid --port: $VALID_MSG"
    fi
    if [ "$EMAIL_GIVEN" = 1 ] && ! validate_email "$EMAIL"; then
        usage_error "Invalid --email: $VALID_MSG"
    fi
    if [ "$PASSWORD_SOURCE" = flag ] && ! validate_password "$PASSWORD"; then
        usage_error "Invalid --password: $VALID_MSG"
    fi
    if [ "$PASSWORD_SOURCE" = env ] && ! validate_password "$PASSWORD"; then
        usage_error "Invalid NETROCK_INIT_PASSWORD: $VALID_MSG"
    fi
}

decide_modes() {
    if [ -t 0 ] && [ "$YES" = 0 ]; then
        INTERACTIVE=1
    fi
    if [ "$INTERACTIVE" = 1 ] && [ -t 1 ] && [ "$NO_ASPIRE" = 0 ] && [ "$DRY_RUN" = 0 ]; then
        ASPIRE_OFFER=1
    fi
    if [ "$YES" = 1 ] && [ "$NAME_GIVEN" = 0 ]; then
        out '--yes needs --name. Example: ./init.sh --name Acme --yes'
        finish 2
    fi
    if [ "$INTERACTIVE" = 0 ] && [ "$YES" = 0 ]; then
        if [ "$DRY_RUN" = 0 ]; then
            out 'No interactive terminal. To run unattended, pass --yes and --name, for example: ./init.sh --name Acme --yes'
            finish 2
        fi
        if [ "$NAME_GIVEN" = 0 ]; then
            out '--dry-run without a terminal needs --name.'
            finish 2
        fi
    fi
}

enter_repo() {
    local dir
    dir=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P) || {
        out 'Internal error: cannot find the folder that contains init.sh.'
        finish 1
    }
    cd -- "$dir" || {
        out "Internal error: cannot change to $dir."
        finish 1
    }
    REPO=$dir
}

# ---------------------------------------------------------------------------
# Validation (4.1 to 4.4). Each sets VALID_MSG and returns 1 on failure.
# ---------------------------------------------------------------------------

is_blank() {
    [ -z "${1//[[:space:]]/}" ]
}

to_lower() {
    printf '%s' "$1" | LC_ALL=C tr '[:upper:]' '[:lower:]'
}

validate_name() {
    local v=$1 r
    VALID_MSG=''
    if is_blank "$v"; then
        VALID_MSG='Project name is required.'
        return 1
    fi
    if ! [[ $v =~ $NAME_RE ]]; then
        VALID_MSG='Project name must start with an uppercase letter and contain only letters and digits (PascalCase), e.g. Acme or InvoiceHub.'
        return 1
    fi
    if [ "${#v}" -gt "$MAX_NAME_LENGTH" ]; then
        VALID_MSG="Project name must be at most $MAX_NAME_LENGTH characters."
        return 1
    fi
    if [ "$(to_lower "$v")" = myproject ] && [ "$v" != MyProject ]; then
        VALID_MSG="Project name $v differs from MyProject only by letter case, which breaks renames on case-insensitive file systems. Pick a different name."
        return 1
    fi
    for r in "${RESERVED_NAMES[@]}"; do
        if [ "$v" = "$r" ]; then
            VALID_MSG="Project name $v clashes with a type the code uses and would not compile. Pick a different name, e.g. ${v}App."
            return 1
        fi
    done
    return 0
}

validate_port() {
    local v=$1
    VALID_MSG=''
    if ! [[ $v =~ $PORT_RE ]]; then
        VALID_MSG='Base port must be a whole number without leading zeros, e.g. 13000.'
        return 1
    fi
    if [ "${#v}" -gt 5 ] || [ "$v" -lt 1024 ] || [ "$v" -gt 65525 ]; then
        VALID_MSG='Base port must be between 1024 and 65525 (the stack uses the base port up to base + 10).'
        return 1
    fi
    return 0
}

validate_email() {
    local v=$1
    VALID_MSG=''
    if ! [[ $v =~ $EMAIL_RE ]]; then
        VALID_MSG='Superuser email must look like name@example.com and use only letters, digits and . _ + - (it is also the login username).'
        return 1
    fi
    if [ "${#v}" -gt 255 ]; then
        VALID_MSG='Superuser email must be at most 255 characters.'
        return 1
    fi
    return 0
}

has_control_chars() {
    local LC_ALL=C
    case $1 in
        *[[:cntrl:]]*) return 0 ;;
    esac
    return 1
}

validate_password() {
    local v=$1
    VALID_MSG=''
    if has_control_chars "$v"; then
        VALID_MSG='Superuser password must not contain control characters such as tabs or line breaks.'
        return 1
    fi
    if [ "${#v}" -lt 6 ] || [ "${#v}" -gt 255 ]; then
        VALID_MSG='Superuser password must be 6 to 255 characters long.'
        return 1
    fi
    case $v in *[abcdefghijklmnopqrstuvwxyz]*) ;; *) VALID_MSG='Superuser password needs at least one lowercase letter, one uppercase letter and one digit.'; return 1 ;; esac
    case $v in *[ABCDEFGHIJKLMNOPQRSTUVWXYZ]*) ;; *) VALID_MSG='Superuser password needs at least one lowercase letter, one uppercase letter and one digit.'; return 1 ;; esac
    case $v in *[0123456789]*) ;; *) VALID_MSG='Superuser password needs at least one lowercase letter, one uppercase letter and one digit.'; return 1 ;; esac
    return 0
}

derive_name_values() {
    NAME_LOWER=$(to_lower "$NAME")
    SLUG=$(printf '%s' "$NAME" | LC_ALL=C sed 's/\([abcdefghijklmnopqrstuvwxyz]\)\([ABCDEFGHIJKLMNOPQRSTUVWXYZ]\)/\1-\2/g' | LC_ALL=C tr '[:upper:]' '[:lower:]')
}

# ---------------------------------------------------------------------------
# Probes shared by preflight, the plan and the steps
# ---------------------------------------------------------------------------

# Runs a read-only probe with a timeout; prints its stdout. Returns 124 on timeout.
probe_with_timeout() {
    local secs=$1 pid ticks=0
    shift
    "$@" </dev/null 2>/dev/null &
    pid=$!
    while kill -0 "$pid" 2>/dev/null; do
        if [ "$ticks" -ge $((secs * 5)) ]; then
            kill -TERM "$pid" 2>/dev/null
            sleep 1
            kill -KILL "$pid" 2>/dev/null
            wait "$pid" 2>/dev/null
            return 124
        fi
        sleep 0.2
        ticks=$((ticks + 1))
    done
    wait "$pid"
}

docker_version() {
    DOCKER_VERSION=''
    command -v docker >/dev/null 2>&1 || return 2
    DOCKER_VERSION=$(probe_with_timeout 10 docker info --format '{{.ServerVersion}}') || return 1
    DOCKER_VERSION=${DOCKER_VERSION%%"$NL"*}
    [ -n "$DOCKER_VERSION" ] || return 1
    return 0
}

port_busy() {
    (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null && return 0
    (exec 3<>"/dev/tcp/::1/$1") 2>/dev/null && return 0
    return 1
}

# Sets BUSY_PORTS (comma list) for the 11 ports of a base (base to base + 10).
check_ports() {
    local base=$1 off p
    BUSY_PORTS=''
    for off in 0 1 2 3 4 5 6 7 8 9 10; do
        p=$((base + off))
        if port_busy "$p"; then
            BUSY_PORTS="${BUSY_PORTS:+$BUSY_PORTS, }$p"
        fi
    done
    [ -z "$BUSY_PORTS" ]
}

is_cleanup_path() {
    case $1 in
        init.sh | init.ps1 | .init/* | docs/initialization.md | docs/sessions/2*.md | \
            docs/sessions/assets/* | .claude/skills/init-verify/* | .github/workflows/claude.yml | \
            .github/workflows/claude-code-review.yml | .github/workflows/init-scripts.yml)
            return 0
            ;;
    esac
    return 1
}

# Files in scope for the content scan and the rename plan (9.1, 3.6). Sets TREE_FILES
# (repo-relative regular files, no symlinks). Inside a repository only files git does not
# ignore are in scope (git ls-files), so init never edits or renames ignored files such as
# .env.local or IDE folders, and a rollback restores everything it touched. Without a
# repository yet (a ZIP copy before step 1) the same .gitignore rules apply through an
# empty scratch git directory in TMPDIR, so the plan matches what the steps do after step 1.
# Skips .git, bin, obj and node_modules anywhere, and the root .init. Returns 1 when git
# could not list the files.
tree_files() {
    local p seg skip errdest=/dev/null
    local gitargs=()
    TREE_FILES=()
    [ -n "$LOG" ] && errdest=$LOG
    if ! git rev-parse --is-inside-work-tree >/dev/null 2>&1; then
        { [ -e .git ] || [ -L .git ]; } && return 1
        if [ -z "$IGNORE_GIT_DIR" ] || [ ! -d "$IGNORE_GIT_DIR" ]; then
            IGNORE_GIT_DIR=$(mktemp -d "${TMPDIR:-/tmp}/netrock-init-scan.XXXXXX" 2>/dev/null) || IGNORE_GIT_DIR=''
            [ -n "$IGNORE_GIT_DIR" ] || return 1
            git init -q --bare "$IGNORE_GIT_DIR" >/dev/null 2>>"$errdest" || return 1
        fi
        gitargs=(--git-dir="$IGNORE_GIT_DIR" --work-tree=.)
    fi
    while IFS= read -r -d '' p; do
        case $p in
            rc=*)
                [ "${p#rc=}" = 0 ] || return 1
                continue
                ;;
        esac
        p=${p#./}
        case $p in .init | .init/*) continue ;; esac
        skip=0
        for seg in "${PRUNE_NAMES[@]}"; do
            case "/$p/" in */"$seg"/*)
                skip=1
                break
                ;;
            esac
        done
        [ "$skip" = 0 ] || continue
        [ -f "$p" ] && [ ! -L "$p" ] || continue
        TREE_FILES+=("$p")
    done < <(git ${gitargs[@]+"${gitargs[@]}"} ls-files -z --cached --others --exclude-standard 2>>"$errdest"; printf 'rc=%s\0' "$?")
    return 0
}

# Content scan (9.1). Arguments: 0|1 (exclude cleanup paths), then fixed strings.
# True when a file name ends in one of SKIP_EXTENSIONS, ignoring case (9.1), like init.ps1.
has_skip_extension() {
    local e rc=1
    shopt -s nocasematch
    for e in "${SKIP_EXTENSIONS[@]}"; do
        case $1 in *."$e")
            rc=0
            break
            ;;
        esac
    done
    shopt -u nocasematch
    return "$rc"
}

# Sets SCAN_FILES (repo-relative). Returns 1 when listing or grep failed (grep exit 2 or more).
scan_files() {
    local exclude_cleanup=$1 p e base rel rc errdest=/dev/null failed=0 i chunk=200
    shift
    local args=()
    local files=()
    SCAN_FILES=()
    for p in "$@"; do
        args+=(-e "$p")
    done
    tree_files || return 1
    for p in ${TREE_FILES[@]+"${TREE_FILES[@]}"}; do
        base=${p##*/}
        for e in "${SKIP_FILES[@]}"; do
            [ "$base" = "$e" ] && continue 2
        done
        has_skip_extension "$base" && continue
        if [ "$exclude_cleanup" = 1 ] && is_cleanup_path "$p"; then
            continue
        fi
        files+=("./$p")
    done
    [ ${#files[@]} -gt 0 ] || return 0
    [ -n "$LOG" ] && errdest=$LOG
    i=0
    while [ "$i" -lt ${#files[@]} ]; do
        rc=''
        while IFS= read -r -d '' p; do
            case $p in
                rc=*)
                    rc=${p#rc=}
                    continue
                    ;;
            esac
            rel=${p#./}
            SCAN_FILES+=("$rel")
        done < <(LC_ALL=C grep -lIF --null "${args[@]}" -- "${files[@]:$i:$chunk}" 2>>"$errdest"; printf 'rc=%s\0' "$?")
        [ "$rc" = 0 ] || [ "$rc" = 1 ] || failed=1
        i=$((i + chunk))
    done
    [ "$failed" = 0 ]
}

# Rename plan (3.6). Sets RENAME_OLD and RENAME_NEW, deepest first. Built from the files
# tree_files lists: each file and each of its folders whose name contains the old name.
# Returns 1 when the files could not be listed.
collect_rename_plan() {
    local p rel base newbase parent slashes key lines='' seen='' old new
    RENAME_OLD=()
    RENAME_NEW=()
    tree_files || return 1
    for p in ${TREE_FILES[@]+"${TREE_FILES[@]}"}; do
        case $p in *MyProject* | *myproject*) ;; *) continue ;; esac
        rel=$p
        while [ -n "$rel" ]; do
            base=${rel##*/}
            parent=''
            case $rel in */*) parent="${rel%/*}/" ;; esac
            case $base in
                *MyProject* | *myproject*)
                    case "$NL$seen" in
                        *"$NL$rel$NL"*) ;;
                        *)
                            seen="$seen$rel$NL"
                            newbase=${base//myproject/$NAME_LOWER}
                            newbase=${newbase//MyProject/$NAME}
                            slashes=${rel//[!\/]/}
                            printf -v key '%04d' $((9999 - ${#slashes}))
                            lines="$lines$key$TAB$rel$TAB$parent$newbase$NL"
                            ;;
                    esac
                    ;;
            esac
            rel=${parent%/}
        done
    done
    [ -n "$lines" ] || return 0
    while IFS="$TAB" read -r key old new; do
        [ -n "$key" ] || continue
        RENAME_OLD+=("$old")
        RENAME_NEW+=("$new")
    done < <(printf '%s' "$lines" | LC_ALL=C sort)
}

# Overlay targets (9.2), sorted. Sets OVERLAY_TARGETS.
collect_overlay_targets() {
    local f
    OVERLAY_TARGETS=()
    [ -d "$OVERLAY_DIR" ] || return 0
    while IFS= read -r f; do
        [ -n "$f" ] && OVERLAY_TARGETS+=("${f#"$OVERLAY_DIR"/}")
    done < <(find "$OVERLAY_DIR" -type f 2>/dev/null | LC_ALL=C sort)
}

# Identity removals from remove.txt. Sets REMOVE_PATHS.
collect_remove_list() {
    local line
    REMOVE_PATHS=()
    [ -f "$REMOVE_LIST" ] || return 0
    while IFS= read -r line || [ -n "$line" ]; do
        line=${line%"$CR"}
        case $line in '' | '#'*) continue ;; esac
        is_blank "$line" && continue
        REMOVE_PATHS+=("$line")
    done <"$REMOVE_LIST"
}

session_files() {
    local f
    SESSION_FILES=()
    for f in docs/sessions/2*.md; do
        [ -f "$f" ] && SESSION_FILES+=("$f")
    done
}

# ---------------------------------------------------------------------------
# Preflight (3)
# ---------------------------------------------------------------------------

preflight_summary_exit() {
    out ''
    out "Preflight failed: $CROSSES problem(s). Nothing was changed."
    finish 3
}

check_template() {
    local f has=0 n slnx
    for f in src/backend/*/appsettings.json src/backend/*/appsettings.Development.json src/frontend/.env.example; do
        [ -f "$f" ] || continue
        if LC_ALL=C grep -qF '{INIT_' "$f" 2>/dev/null; then
            has=1
        fi
    done
    if [ -f src/backend/MyProject.slnx ] && [ -d src/frontend ] && [ "$has" = 1 ]; then
        row ok 'NETrock template (src/backend/MyProject.slnx)'
        return 0
    fi
    if [ "$has" = 0 ] && [ ! -d .init ]; then
        n='<Name>'
        set -- src/backend/*.slnx
        if [ $# -eq 1 ] && [ -f "$1" ]; then
            slnx=${1##*/}
            n=${slnx%.slnx}
        fi
        row x 'This project is already initialized (no {INIT_ placeholders left)'
        hint 'init only runs on a fresh NETrock template. Nothing to do.'
        hint 'If a previous run said "initialized but not committed", commit it now:'
        hint '  git add -A'
        hint "  git commit -m \"chore: initialize $n from the NETrock template\""
        return 1
    fi
    row x 'The template looks incomplete or partially initialized'
    hint 'Fix: roll back with git (git reset --hard <your last commit>, then remove untracked files) or start from a fresh copy.'
    return 1
}

check_git() {
    local v top prefix st nls n uname uemail gerr
    if ! command -v git >/dev/null 2>&1; then
        row x 'git not found'
        hint 'Install: https://git-scm.com/downloads (macOS: xcode-select --install, Windows: winget install --id Git.Git -e)'
        return 0
    fi
    v=$(git --version 2>/dev/null)
    row ok "git ${v#git version }"

    top=$(git rev-parse --show-toplevel 2>/dev/null)
    if [ -z "$top" ] && { [ -e .git ] || [ -L .git ]; }; then
        # A .git exists but git cannot use it (for example safe.directory): never re-init it.
        gerr=$(git rev-parse --show-toplevel 2>&1 >/dev/null)
        REPO_STATE='unreadable'
        row x 'Git cannot read the repository in this folder'
        hint "git says: ${gerr%%"$NL"*}"
        return 0
    fi
    if [ -z "$top" ]; then
        REPO_STATE='none'
        row warn 'Not a git repository: init will create one with a baseline commit first'
    else
        # Ask git whether this folder is the repository root instead of comparing path
        # strings: case-insensitive or Unicode-normalizing file systems (macOS APFS) can
        # spell the same folder differently in pwd -P and --show-toplevel.
        if ! prefix=$(git rev-parse --show-prefix 2>/dev/null) || [ -n "$prefix" ]; then
            REPO_STATE='nested'
            row x "This folder is inside another git repository ($top)"
            hint 'Fix: copy the template into its own folder, outside any other repository, and run init there.'
            return 0
        fi
        if git rev-parse --verify -q HEAD >/dev/null 2>&1; then
            REPO_STATE='ok'
            START_SHA=$(git rev-parse HEAD 2>/dev/null)
            BRANCH=$(git symbolic-ref --short -q HEAD 2>/dev/null)
            if [ -n "$BRANCH" ]; then
                row ok "Git repository (HEAD ${START_SHA:0:7} on $BRANCH)"
            else
                row ok "Git repository (HEAD ${START_SHA:0:7} on detached HEAD)"
            fi
        else
            REPO_STATE='empty'
            row warn 'Repository has no commits: init will create a baseline commit first'
        fi
    fi

    if [ "$REPO_STATE" = ok ]; then
        if st=$(git status --porcelain --untracked-files=normal 2>/dev/null); then
            if [ -z "$st" ]; then
                row ok 'Working tree is clean'
            else
                nls=${st//[!$NL]/}
                n=$((${#nls} + 1))
                row x "Working tree has uncommitted changes ($n paths)"
                hint 'Fix: commit or stash them (git stash -u). Ignored files are fine.'
                hint 'If an earlier init run stopped with --keep-on-failure, roll back with the commands it printed.'
            fi
        else
            gerr=$(git status --porcelain --untracked-files=normal 2>&1 >/dev/null)
            row x 'Working tree status could not be read'
            hint "git says: ${gerr%%"$NL"*}"
        fi
    fi

    if [ "$REPO_STATE" != ok ] || [ "$NO_COMMIT" = 0 ]; then
        uname=$(git config --get user.name 2>/dev/null)
        uemail=$(git config --get user.email 2>/dev/null)
        if [ -n "$uname" ] && [ -n "$uemail" ]; then
            row ok "Git identity $uname <$uemail>"
        else
            row x 'Git user.name or user.email is not set'
            hint 'Fix: git config --global user.name "Your Name"'
            hint '     git config --global user.email you@example.com'
        fi
        if [ "$(git config --get --type=bool commit.gpgsign 2>/dev/null)" = true ]; then
            row warn 'Commits will be signed (commit.gpgsign): keep your signing key or agent unlocked'
        fi
    fi
}

# Returns 0 when version a (3 parts) >= b (3 parts).
version_ge() {
    if [ $((10#$1)) -ne $((10#$4)) ]; then
        [ $((10#$1)) -gt $((10#$4)) ]
        return
    fi
    if [ $((10#$2)) -ne $((10#$5)) ]; then
        [ $((10#$2)) -gt $((10#$5)) ]
        return
    fi
    [ $((10#$3)) -ge $((10#$6)) ]
}

check_dotnet() {
    local gj re pmaj pmin ppat pinned sdks line v installed='' best='' bmaj=0 bmin=0 bpat=0 dv
    local vre='^([0-9]+)\.([0-9]+)\.([0-9]+)(.*)$'
    gj=$(cat global.json 2>/dev/null)
    re='"version"[[:space:]]*:[[:space:]]*"([0-9]+)\.([0-9]+)\.([0-9]+)"'
    if ! [[ $gj =~ $re ]]; then
        row x '.NET SDK version not found in global.json (sdk.version)'
        hint 'Fix: restore global.json from the template (git checkout -- global.json).'
        return 0
    fi
    pmaj=${BASH_REMATCH[1]}
    pmin=${BASH_REMATCH[2]}
    ppat=${BASH_REMATCH[3]}
    pinned="$pmaj.$pmin.$ppat"
    if command -v dotnet >/dev/null 2>&1; then
        sdks=$(DOTNET_NOLOGO=1 dotnet --list-sdks </dev/null 2>/dev/null)
        while IFS= read -r line; do
            v=${line%% *}
            [[ $v =~ $vre ]] || continue
            installed="${installed:+$installed, }$v"
            [ "${BASH_REMATCH[1]}" = "$pmaj" ] || continue
            version_ge "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}" "${BASH_REMATCH[3]}" "$pmaj" "$pmin" "$ppat" || continue
            if [ -n "${BASH_REMATCH[4]}" ] && [ "${BASH_REMATCH[2]}.${BASH_REMATCH[3]}" = "$pmin.$ppat" ]; then
                continue
            fi
            if [ -z "$best" ] || ! version_ge "$bmaj" "$bmin" "$bpat" "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}" "${BASH_REMATCH[3]}"; then
                best=$v
                bmaj=${BASH_REMATCH[1]}
                bmin=${BASH_REMATCH[2]}
                bpat=${BASH_REMATCH[3]}
            fi
        done < <(printf '%s\n' "$sdks")
    fi
    if [ -z "$best" ]; then
        row x ".NET SDK $pmaj.x >= $pinned not found (installed: ${installed:-none})"
        hint "Install: https://dotnet.microsoft.com/download/dotnet/$pmaj.0 (Windows: winget install Microsoft.DotNet.SDK.$pmaj, macOS: brew install --cask dotnet-sdk)"
        return 0
    fi
    row ok ".NET SDK $best (global.json requires $pmaj.x >= $pinned)"
    dv=$(DOTNET_NOLOGO=1 dotnet --version </dev/null 2>/dev/null)
    if [ -n "$dv" ] && [ "${dv%%.*}" != "$pmaj" ]; then
        row warn "dotnet will use SDK $dv here (global.json rollForward); the build targets $pmaj.x"
    fi
}

check_node() {
    local nv='' re='^v([0-9]+)\.'
    if command -v node >/dev/null 2>&1; then
        nv=$(node --version </dev/null 2>/dev/null)
    fi
    if [[ $nv =~ $re ]] && [ "${BASH_REMATCH[1]}" -ge "$MIN_NODE_MAJOR" ]; then
        row ok "Node.js $nv"
    else
        row x "Node.js $MIN_NODE_MAJOR or later not found (found ${nv:-nothing})"
        hint 'Install: https://nodejs.org/ (Windows: winget install OpenJS.NodeJS.LTS, macOS: brew install node)'
    fi
}

check_pnpm() {
    local pj re pinned='' pmaj='' pv='' line found=''
    pj=$(cat src/frontend/package.json 2>/dev/null)
    re='"packageManager"[[:space:]]*:[[:space:]]*"pnpm@(([0-9]+)[^"+]*)'
    if [[ $pj =~ $re ]]; then
        pinned=${BASH_REMATCH[1]}
        pmaj=${BASH_REMATCH[2]}
    fi
    if command -v pnpm >/dev/null 2>&1; then
        pv=$(cd src/frontend && COREPACK_ENABLE_DOWNLOAD_PROMPT=0 pnpm --version </dev/null 2>/dev/null)
        while IFS= read -r line; do
            case $line in [0-9]*.*) found=$line ;; esac
        done < <(printf '%s\n' "$pv")
    fi
    if [ -n "$found" ] && { [ -z "$pmaj" ] || [ "${found%%.*}" = "$pmaj" ]; }; then
        if [ -n "$pinned" ]; then
            row ok "pnpm $found (package.json pins pnpm@$pinned)"
        else
            row ok "pnpm $found"
        fi
    else
        row x "pnpm ${pmaj:-?}.x not found (found ${found:-nothing})"
        hint 'Fix: npm install -g corepack, then corepack enable (Node 25+ no longer bundles corepack)'
    fi
}

check_dotnet_ef() {
    local tj re
    tj=$(cat .config/dotnet-tools.json 2>/dev/null)
    case $tj in
        *'"dotnet-ef"'*) ;;
        *)
            row x '.config/dotnet-tools.json with dotnet-ef not found'
            hint 'Fix: restore it from the template (git checkout -- .config/dotnet-tools.json) or pass --no-migration'
            return 0
            ;;
    esac
    re='"dotnet-ef"[[:space:]]*:[[:space:]]*[{][^}]*"version"[[:space:]]*:[[:space:]]*"([^"]+)"'
    if [[ $tj =~ $re ]]; then
        row ok "dotnet-ef ${BASH_REMATCH[1]} (local tool, restored during init)"
    else
        row ok 'dotnet-ef (local tool, restored during init)'
    fi
}

check_docker() {
    docker_version
    case $? in
        0) row ok "Docker $DOCKER_VERSION is running" ;;
        2)
            row warn 'Docker not found: you need it to run the app, not to initialize it'
            hint 'Install: https://docs.docker.com/get-docker/'
            ;;
        *)
            row warn 'Docker is not running: you need it to run the app, not to initialize it'
            hint 'Fix: start Docker Desktop (or the docker service) before you start the app.'
            ;;
    esac
}

build_runs() {
    [ "$NO_BUILD" = 0 ] || [ "$NO_MIGRATION" = 0 ]
}

check_environment() {
    out 'NETrock project initialization'
    out ''
    heading 'Checking prerequisites'
    if ! check_template; then
        preflight_summary_exit
    fi
    check_git
    if build_runs; then
        check_dotnet
    fi
    check_node
    check_pnpm
    if [ "$NO_MIGRATION" = 0 ]; then
        check_dotnet_ef
    fi
    if [ "$ASPIRE_OFFER" = 1 ]; then
        check_docker
    fi
    if [ "$CROSSES" -gt 0 ]; then
        preflight_summary_exit
    fi
}

input_ended() {
    printf '\n'
    out 'Input ended before all answers were given. To run unattended, pass --yes and --name.'
    finish 2
}

prompt_inputs() {
    local ans
    [ "$INTERACTIVE" = 1 ] || return 0
    if [ "$NAME_GIVEN" = 0 ] || [ "$PORT_GIVEN" = 0 ] || [ "$EMAIL_GIVEN" = 0 ] || [ "$PASSWORD_SOURCE" = default ] ||
        [ "$WORKSPACES_GIVEN" = 0 ]; then
        out ''
    fi
    if [ "$NAME_GIVEN" = 0 ]; then
        while :; do
            IFS= read -r -p 'Project name (PascalCase, e.g. Acme): ' ans || input_ended
            if validate_name "$ans"; then
                NAME=$ans
                break
            fi
            out "  $VALID_MSG"
        done
    fi
    if [ "$PORT_GIVEN" = 0 ]; then
        while :; do
            IFS= read -r -p "Base port [$DEFAULT_PORT]: " ans || input_ended
            if is_blank "$ans"; then
                PORT=$DEFAULT_PORT
                break
            fi
            if validate_port "$ans"; then
                PORT=$ans
                break
            fi
            out "  $VALID_MSG"
        done
    fi
    if [ "$EMAIL_GIVEN" = 0 ]; then
        while :; do
            IFS= read -r -p "Dev superuser email [$DEFAULT_EMAIL]: " ans || input_ended
            if is_blank "$ans"; then
                EMAIL=$DEFAULT_EMAIL
                break
            fi
            if validate_email "$ans"; then
                EMAIL=$ans
                break
            fi
            out "  $VALID_MSG"
        done
    fi
    if [ "$PASSWORD_SOURCE" = default ]; then
        while :; do
            IFS= read -r -s -p 'Dev superuser password (Enter keeps the default): ' ans || input_ended
            printf '\n' >&2
            if is_blank "$ans"; then
                PASSWORD=$DEFAULT_PASSWORD
                break
            fi
            if validate_password "$ans"; then
                PASSWORD=$ans
                PASSWORD_SOURCE='prompt'
                break
            fi
            out "  $VALID_MSG"
        done
    fi
    if [ "$WORKSPACES_GIVEN" = 0 ]; then
        out 'Workspaces:'
        out '  1) Single workspace (default): one workspace for the whole app'
        out '  2) Multiple workspaces: separate memberships and invitations per workspace'
        while :; do
            IFS= read -r -p 'Workspaces [1]: ' ans || input_ended
            case $(to_lower "$ans") in
                '' | 1 | single) WORKSPACES='single'; break ;;
                2 | multiple) WORKSPACES='multiple'; break ;;
            esac
            if is_blank "$ans"; then
                WORKSPACES='single'
                break
            fi
            out '  Please answer 1 or 2.'
        done
    fi
}

# Sets WORKSPACES_TEXT, the selected mode as shown in the plan and the summary.
workspaces_text() {
    if [ "$WORKSPACES" = multiple ]; then
        WORKSPACES_TEXT="multiple (stored in src/backend/$NAME.AppHost/appsettings.json)"
    else
        WORKSPACES_TEXT='single (default)'
    fi
}

check_inputs() {
    local i list='' cand found=''
    out ''
    heading 'Checking inputs'
    row ok "Project name $NAME (slug $SLUG)"
    if [ "$NAME" != MyProject ]; then
        collect_rename_plan
        i=0
        while [ "$i" -lt ${#RENAME_NEW[@]} ]; do
            if [ -e "${RENAME_NEW[$i]}" ] || [ -L "${RENAME_NEW[$i]}" ]; then
                list="$list${RENAME_NEW[$i]}$NL"
            fi
            i=$((i + 1))
        done
        if [ -z "$list" ]; then
            row ok 'Rename targets are free'
        else
            row x 'These paths already exist and would block the rename:'
            while IFS= read -r i; do
                [ -n "$i" ] || continue
                printf '        %s\n' "$i"
                PREFLIGHT_LOG="${PREFLIGHT_LOG}        $i${NL}"
            done < <(printf '%s' "$list")
            hint 'Fix: delete them (leftovers from an earlier run), or roll back with the commands an earlier run printed.'
        fi
    fi
    if check_ports "$PORT"; then
        row ok "Ports $PORT-$((PORT + 10)) are free"
    else
        row x "Ports in use: $BUSY_PORTS"
        i=1
        while [ "$i" -le 20 ]; do
            cand=$((PORT + 20 * i))
            [ "$cand" -le 65525 ] || break
            if check_ports "$cand"; then
                found=$cand
                break
            fi
            i=$((i + 1))
        done
        if [ -n "$found" ]; then
            hint "Fix: stop what uses them, or pick another base port, e.g. --port $found"
        else
            hint 'Fix: stop what uses them, or pick another base port.'
        fi
    fi
    row ok "Dev superuser $EMAIL" 'Dev superuser (email redacted in the log)'
    row ok 'Dev superuser password meets the backend policy'
    if [ "$CROSSES" -gt 0 ]; then
        preflight_summary_exit
    fi
}

# ---------------------------------------------------------------------------
# Plan (5)
# ---------------------------------------------------------------------------

build_step_list() {
    STEP_IDS=()
    SKIPPED=()
    [ "$REPO_STATE" != ok ] && STEP_IDS+=(1)
    STEP_IDS+=(2)
    if [ "$NAME" != MyProject ]; then
        STEP_IDS+=(3)
    else
        SKIPPED+=('Renaming (the name stays MyProject)')
    fi
    STEP_IDS+=(4 5)
    if [ "$NO_MIGRATION" = 0 ]; then
        STEP_IDS+=(6)
    else
        SKIPPED+=('Restoring .NET tools (--no-migration)')
    fi
    if build_runs; then
        STEP_IDS+=(7 8)
    else
        SKIPPED+=('Restoring packages (--no-build --no-migration)' 'Building the solution (Release) (--no-build --no-migration)')
    fi
    if [ "$NO_MIGRATION" = 0 ]; then
        STEP_IDS+=(9)
    else
        SKIPPED+=('Creating the initial migration (--no-migration)')
    fi
    if [ "$NO_BUILD" = 0 ]; then
        STEP_IDS+=(10)
    else
        SKIPPED+=('Running the tests (--no-build)')
    fi
    STEP_IDS+=(11 12)
    if [ "$NO_COMMIT" = 0 ]; then
        STEP_IDS+=(13)
    else
        SKIPPED+=('Committing (--no-commit)')
    fi
    STEP_COUNT=${#STEP_IDS[@]}
}

choose_log_path() {
    LOG_DIR=${TMPDIR:-/tmp}
    while [ "${#LOG_DIR}" -gt 1 ] && [ "${LOG_DIR%/}" != "$LOG_DIR" ]; do
        LOG_DIR=${LOG_DIR%/}
    done
    PLANNED_LOG="$LOG_DIR/netrock-init-$(date '+%Y%m%d-%H%M%S').log"
}

git_plan_line() {
    local tail='rolled back on failure' base_tail='rolled back to the baseline on failure'
    if [ "$KEEP" = 1 ]; then
        tail='kept as is on failure (--keep-on-failure)'
        base_tail=$tail
    fi
    if [ "$REPO_STATE" = ok ]; then
        if [ "$NO_COMMIT" = 1 ]; then
            GIT_LINE="no commit (--no-commit); $tail"
        elif [ -n "$BRANCH" ]; then
            GIT_LINE="one commit at the end on $BRANCH (now at ${START_SHA:0:7}); $tail"
        else
            GIT_LINE="one commit at the end on detached HEAD (now at ${START_SHA:0:7}); $tail"
        fi
    elif [ "$REPO_STATE" = empty ]; then
        if [ "$NO_COMMIT" = 1 ]; then
            GIT_LINE="creates a baseline commit; changes stay uncommitted; $base_tail"
        else
            GIT_LINE="creates a baseline commit, then one commit at the end; $base_tail"
        fi
    elif [ "$NO_COMMIT" = 1 ]; then
        GIT_LINE="creates a repository with a baseline commit; changes stay uncommitted; $base_tail"
    else
        GIT_LINE="creates a repository with a baseline commit, then one commit at the end; $base_tail"
    fi
}

print_plan() {
    local i id label width edit_list='' f n items=() cleanup p
    PHASE='plan'
    choose_log_path
    build_step_list
    git_plan_line

    out ''
    heading 'Plan'
    field 'Project' "$NAME (slug $SLUG)"
    field 'Folder' "$REPO"
    field 'Ports' "frontend $PORT, Aspire dashboard $((PORT + 1)), API $((PORT + 2)), pgAdmin $((PORT + 3)),"
    out "              Postgres $((PORT + 4)), RustFS $((PORT + 5)), RustFS console $((PORT + 6)), MailPit SMTP $((PORT + 7)),"
    out "              MailPit $((PORT + 8)), Aspire OTLP $((PORT + 9)), Aspire resource service $((PORT + 10))"
    case $PASSWORD_SOURCE in
        env) field 'Superuser' "$EMAIL / (from NETROCK_INIT_PASSWORD, dev only)" ;;
        *)
            if [ "$PASSWORD" = "$DEFAULT_PASSWORD" ]; then
                field 'Superuser' "$EMAIL / $PASSWORD (default, dev only)"
            else
                field 'Superuser' "$EMAIL / (as entered, dev only)"
            fi
            ;;
    esac
    workspaces_text
    field 'Workspaces' "$WORKSPACES_TEXT"
    field 'Git' "$GIT_LINE"
    if [ "$DRY_RUN" = 1 ]; then
        field 'Log' '(not written in a dry run)'
    else
        field 'Log' "$PLANNED_LOG"
    fi

    out ''
    heading 'Steps'
    width=$((${#STEP_COUNT} * 2 + 3))
    i=0
    for id in "${STEP_IDS[@]}"; do
        i=$((i + 1))
        set_step_title "$id"
        printf -v label "%-${width}s" "[$i/$STEP_COUNT]"
        out "  $label $STEP_TITLE"
    done
    if [ ${#SKIPPED[@]} -eq 0 ]; then
        out '  Skipped none'
    else
        print_list_field 'Skipped' "${SKIPPED[@]}"
    fi

    out ''
    heading 'Changes'
    collect_overlay_targets
    collect_remove_list
    if [ ${#OVERLAY_TARGETS[@]} -gt 0 ]; then
        print_list_field 'Replace' "${OVERLAY_TARGETS[@]}"
    fi
    if [ ${#REMOVE_PATHS[@]} -gt 0 ]; then
        print_list_field 'Remove' "${REMOVE_PATHS[@]}"
    fi
    if [ "$NAME" != MyProject ]; then
        collect_rename_plan
        field 'Rename' "${#RENAME_OLD[@]} paths"
        if [ "$DRY_RUN" = 1 ]; then
            i=0
            while [ "$i" -lt ${#RENAME_OLD[@]} ]; do
                out "              ${RENAME_OLD[$i]} -> ${RENAME_NEW[$i]}"
                i=$((i + 1))
            done
        fi
        scan_files 1 MyProject myproject '{INIT_'
    else
        field 'Rename' 'none (the name stays MyProject)'
        scan_files 1 '{INIT_'
    fi
    for f in ${SCAN_FILES[@]+"${SCAN_FILES[@]}"} ${OVERLAY_TARGETS[@]+"${OVERLAY_TARGETS[@]}"}; do
        case "$NL$edit_list" in *"$NL$f$NL"*) continue ;; esac
        edit_list="$edit_list$f$NL"
    done
    n=0
    while IFS= read -r f; do
        [ -n "$f" ] && n=$((n + 1))
    done < <(printf '%s' "$edit_list")
    field 'Edit' "$n files"
    if [ "$DRY_RUN" = 1 ]; then
        while IFS= read -r f; do
            [ -n "$f" ] && out "              $f"
        done < <(printf '%s' "$edit_list" | LC_ALL=C sort)
    fi

    session_files
    for p in "${CLEANUP_PATHS[@]}"; do
        if [ "$p" = 'docs/sessions/2*.md' ]; then
            if [ "$DRY_RUN" = 1 ]; then
                for cleanup in ${SESSION_FILES[@]+"${SESSION_FILES[@]}"}; do
                    items+=("$cleanup")
                done
            elif [ ${#SESSION_FILES[@]} -gt 0 ]; then
                items+=("$p (${#SESSION_FILES[@]} files)")
            fi
        elif [[ $REQUIRED_CLEANUP == *" $p "* ]]; then
            items+=("$p")
        elif [[ $p == */ ]]; then
            [ -d "${p%/}" ] && items+=("$p")
        else
            [ -f "$p" ] && items+=("$p")
        fi
    done
    print_list_field 'Clean up' "${items[@]}"
}

confirm_plan() {
    local ans
    [ "$INTERACTIVE" = 1 ] || return 0
    out ''
    while :; do
        IFS= read -r -p 'Proceed? [Y/n] ' ans || input_ended
        if is_blank "$ans"; then
            return 0
        fi
        case $(to_lower "$ans") in
            y | yes) return 0 ;;
            n | no)
                out 'Aborted. Nothing was changed.'
                finish 4
                ;;
        esac
        out '  Please answer y or n.'
    done
}

# ---------------------------------------------------------------------------
# Log (12)
# ---------------------------------------------------------------------------

# Creates $1 as a new private regular file and never reuses an existing entry.
# noclobber only refuses existing regular files and opening a planted FIFO
# blocks, so the file is made by mktemp (O_EXCL, 0600) and hard-linked to the
# final name: link() fails on any existing entry and never opens the target.
# Sets CLAIM_ERR on failure.
claim_log_file() {
    local path=$1 tmp rc=1
    CLAIM_ERR=''
    if [ -e "$path" ] || [ -L "$path" ]; then
        CLAIM_ERR='File exists'
        return 1
    fi
    if ! tmp=$( (umask 077 && mktemp "$LOG_DIR/netrock-init-claim.XXXXXX") 2>&1); then
        CLAIM_ERR=$tmp
        return 1
    fi
    if CLAIM_ERR=$(ln -n "$tmp" "$path" 2>&1); then
        if [ -f "$path" ] && [ ! -L "$path" ] && [ "$path" -ef "$tmp" ]; then
            rc=0
        else
            CLAIM_ERR='File exists'
        fi
    fi
    rm -f "$tmp"
    return $rc
}

create_log() {
    LOG=''
    if ! claim_log_file "$PLANNED_LOG"; then
        PLANNED_LOG="${PLANNED_LOG%.log}-$$.log"
        if ! claim_log_file "$PLANNED_LOG"; then
            out "Cannot create the log file in $LOG_DIR: ${CLAIM_ERR:-unknown error}"
            finish 1
        fi
    fi
    LOG=$PLANNED_LOG
    {
        printf '%s\n' 'init.sh log'
        printf 'started: %s\n' "$(timestamp)"
        printf 'os: %s\n' "$(uname -sr 2>/dev/null)"
        printf 'shell: bash %s\n' "$BASH_VERSION"
        printf 'repo: %s\n' "$REPO"
        case $REPO_STATE in
            ok) printf 'start: %s on %s\n' "$START_SHA" "${BRANCH:-detached HEAD}" ;;
            empty) printf '%s\n' 'start: repository without commits' ;;
            *) printf '%s\n' 'start: no repository' ;;
        esac
        printf '%s\n' 'options:'
        printf '  name: %s\n  slug: %s\n' "$NAME" "$SLUG"
        printf '  base port: %s (frontend %s, Aspire dashboard %s, API %s, pgAdmin %s, Postgres %s, RustFS %s, RustFS console %s, MailPit SMTP %s, MailPit %s, Aspire OTLP %s, Aspire resource service %s)\n' \
            "$PORT" "$PORT" $((PORT + 1)) $((PORT + 2)) $((PORT + 3)) $((PORT + 4)) $((PORT + 5)) $((PORT + 6)) $((PORT + 7)) $((PORT + 8)) $((PORT + 9)) $((PORT + 10))
        printf '%s\n' '  email: (redacted)'
        if [ "$PASSWORD" = "$DEFAULT_PASSWORD" ]; then
            printf '%s\n' '  password: default'
        else
            printf '%s\n' '  password: custom (redacted)'
        fi
        printf '  workspaces: %s\n' "$WORKSPACES"
        printf '  yes: %s, dry-run: %s, no-migration: %s, no-build: %s, no-commit: %s, no-aspire: %s, keep-on-failure: %s\n' \
            "$YES" "$DRY_RUN" "$NO_MIGRATION" "$NO_BUILD" "$NO_COMMIT" "$NO_ASPIRE" "$KEEP"
        printf '  interactive: %s, fancy output: %s\n' "$INTERACTIVE" "$FANCY"
        printf '%s\n' 'preflight:'
        printf '%s' "$PREFLIGHT_LOG"
    } >>"$LOG" 2>/dev/null
}

# ---------------------------------------------------------------------------
# Step framework (6.3, 7)
# ---------------------------------------------------------------------------

draw_running() {
    local e=$((SECONDS - STEP_START))
    printf '\r  [%s/%s] %s  %d:%02d\033[K' "$CUR_K" "$STEP_COUNT" "$CUR_TITLE" $((e / 60)) $((e % 60))
}

step_begin() {
    CUR_STEP=$1
    CUR_K=$((CUR_K + 1))
    set_step_title "$1"
    CUR_TITLE=$STEP_TITLE
    STEP_START=$SECONDS
    PROBLEMS=()
    STEP_WARNINGS=()
    log_line ''
    log_line "==> [$CUR_K/$STEP_COUNT] $CUR_TITLE"
    log_line "started: $(timestamp)"
    if [ "$FANCY" = 1 ]; then
        draw_running
    else
        out "[$CUR_K/$STEP_COUNT] $CUR_TITLE..."
    fi
}

step_ok() {
    local w
    fmt_duration $((SECONDS - STEP_START))
    if [ "$FANCY" = 1 ]; then
        printf '\r\033[K  %s%s%s [%s/%s] %s  %s\n' "$C_GREEN" "$GLYPH_OK" "$C_RESET" "$CUR_K" "$STEP_COUNT" "$CUR_TITLE" "$DUR"
    else
        out "[$CUR_K/$STEP_COUNT] done in $DUR"
    fi
    for w in ${STEP_WARNINGS[@]+"${STEP_WARNINGS[@]}"}; do
        glyph_line warn "$w" '      '
        log_line "warning: $w"
    done
    log_line "<== [$CUR_K/$STEP_COUNT] done in $DUR"
    COMPLETED+=("$CUR_TITLE")
}

step_fail_line() {
    fmt_duration $((SECONDS - STEP_START))
    if [ "$FANCY" = 1 ]; then
        printf '\r\033[K  %s%s%s [%s/%s] %s failed after %s\n' "$C_RED" "$GLYPH_X" "$C_RESET" "$CUR_K" "$STEP_COUNT" "$CUR_TITLE" "$DUR"
    else
        out "[$CUR_K/$STEP_COUNT] failed after $DUR"
    fi
    log_line "<== [$CUR_K/$STEP_COUNT] failed after $DUR"
}

problem() {
    PROBLEMS+=("$1")
    log_line "error: $1"
}

# Failure of a command step: the step line, then the tail, command and log (7.2).
fail_command_step() {
    step_fail_line
    out ''
    if [ -z "$LAST_TAIL" ]; then
        out '  The command printed nothing.'
    else
        out '  Last 30 lines of output:'
        printf '%s\n' "$LAST_TAIL"
    fi
    out "  Command:  $LAST_COMMAND"
    out "  Full log: $LOG"
}

# Failure of an in-script step: the step line, then the problems (7.2).
# Optional argument: the exit code (default 5).
fail_script_step() {
    local p
    step_fail_line
    out ''
    out '  Problems:'
    for p in ${PROBLEMS[@]+"${PROBLEMS[@]}"}; do
        out "    $p"
    done
    out "  Full log: $LOG"
    handle_failure "${1:-5}"
}

display_command() {
    local a s=''
    for a in "$@"; do
        case $a in
            *' '*) s="$s \"$a\"" ;;
            *) s="$s $a" ;;
        esac
    done
    LAST_COMMAND=${s# }
}

# Runs one external command for the current step (7.1). Returns its exit code.
run_step_command() {
    local rc kind=$1 cr_expr esc_expr
    shift
    display_command "$@"
    log_line "\$ $LAST_COMMAND"
    log_line "(cwd: $REPO)"
    log_line "at: $(timestamp)"
    CAP_FILE=$(mktemp "$LOG_DIR/netrock-init-capture.XXXXXX" 2>/dev/null) || {
        CAP_FILE=''
        LAST_TAIL='    could not create a capture file next to the log'
        log_line 'error: could not create a capture file'
        return 1
    }
    if [ "$kind" = dotnet ]; then
        DOTNET_RAN=1
        (
            export DOTNET_NOLOGO=1 MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
            exec "$@"
        ) >"$CAP_FILE" 2>&1 </dev/null &
    else
        (
            export GIT_TERMINAL_PROMPT=0
            exec "$@"
        ) >"$CAP_FILE" 2>&1 </dev/null &
    fi
    CHILD_PID=$!
    if [ "$FANCY" = 1 ]; then
        while kill -0 "$CHILD_PID" 2>/dev/null; do
            draw_running
            sleep 1
        done
    fi
    wait "$CHILD_PID"
    rc=$?
    CHILD_PID=''
    LAST_TAIL=''
    if [ -s "$CAP_FILE" ]; then
        cr_expr="s/${CR}\$//"
        esc_expr="s/${ESC}\\[[0-9;?]*[A-Za-z]//g"
        LAST_TAIL=$(tail -n 30 "$CAP_FILE" | LC_ALL=C sed -e "$cr_expr" -e "$esc_expr" -e 's/^/    /')
    fi
    cat "$CAP_FILE" >>"$LOG" 2>/dev/null
    fmt_duration $((SECONDS - STEP_START))
    log_line "<== exit $rc after $DUR"
    rm -f -- "$CAP_FILE"
    CAP_FILE=''
    return "$rc"
}

terminate_child() {
    local ticks=0
    if [ -n "$CHILD_PID" ] && kill -0 "$CHILD_PID" 2>/dev/null; then
        kill -TERM "$CHILD_PID" 2>/dev/null
        while kill -0 "$CHILD_PID" 2>/dev/null && [ "$ticks" -lt 50 ]; do
            sleep 0.2
            ticks=$((ticks + 1))
        done
        if kill -0 "$CHILD_PID" 2>/dev/null; then
            kill -KILL "$CHILD_PID" 2>/dev/null
        fi
        wait "$CHILD_PID" 2>/dev/null
        log_line "terminated the running command ($LAST_COMMAND)"
    fi
    CHILD_PID=''
    if [ -n "$CAP_FILE" ]; then
        cat "$CAP_FILE" >>"$LOG" 2>/dev/null
        rm -f -- "$CAP_FILE"
        CAP_FILE=''
    fi
}

# Creates the private temp directory used by the in-script steps.
priv_dir_create() {
    [ -n "$PRIV_DIR" ] && [ -d "$PRIV_DIR" ] && return 0
    PRIV_DIR=$( (umask 077 && mktemp -d "$LOG_DIR/netrock-init.XXXXXX") 2>/dev/null) || PRIV_DIR=''
    [ -n "$PRIV_DIR" ] && [ -d "$PRIV_DIR" ]
}

priv_dir_remove() {
    if [ -n "$PRIV_DIR" ] && [ -d "$PRIV_DIR" ]; then
        rm -rf -- "$PRIV_DIR"
    fi
    PRIV_DIR=''
}

# Rewrites one repo-relative file through sed (9.1): only changed files are
# written, in place, so mode, BOM, line endings and a missing final newline
# stay as they were. Sets REWRITE_CHANGED.
rewrite_file() {
    local f=$1 tmp err
    shift
    REWRITE_CHANGED=0
    tmp="$PRIV_DIR/rewrite.tmp"
    if ! err=$(LC_ALL=C sed "$@" "./$f" 2>&1 >"$tmp"); then
        problem "$f: ${err:-sed failed}"
        return 1
    fi
    if cmp -s "./$f" "$tmp"; then
        rm -f -- "$tmp"
        return 0
    fi
    if ! err=$(cat "$tmp" 2>&1 >"./$f"); then
        problem "$f: ${err:-write failed}"
        rm -f -- "$tmp"
        return 1
    fi
    rm -f -- "$tmp"
    REWRITE_CHANGED=1
    return 0
}

# ---------------------------------------------------------------------------
# Recovery (8)
# ---------------------------------------------------------------------------

# Invariant 16.8: every destructive command needs a validated name, a full
# START_SHA recorded by this run and the script folder as working directory.
destructive_guard() {
    GUARD_REASON=''
    if [ -z "$NAME" ] || ! validate_name "$NAME"; then
        GUARD_REASON='the project name is not valid'
        return 1
    fi
    if ! [[ $START_SHA =~ ^[0-9a-f]{40}([0-9a-f]{24})?$ ]]; then
        GUARD_REASON='no start commit was recorded'
        return 1
    fi
    if [ -z "$REPO" ] || [ "$(pwd -P)" != "$REPO" ]; then
        GUARD_REASON='the working directory is not the project folder'
        return 1
    fi
    return 0
}

print_manual_rollback() {
    local indent=$1
    out "${indent}git reset --hard ${START_SHA:-<the commit before init>}"
    out "${indent}git clean -fd"
    if [ "$NAME" != MyProject ]; then
        out "${indent}rm -rf src/backend/$NAME.* src/backend/tests/$NAME.*"
    fi
}

rollback_failed() {
    glyph_line x "ROLLBACK FAILED: $1."
    out "  The project is half-initialized. Restore it by hand from $REPO:"
    print_manual_rollback '    '
    out '  Then check that git status shows a clean tree.'
    out "  Full log: $LOG"
    log_line "rollback failed: $1"
}

remove_renamed_leftovers() {
    local d sub f
    LEFTOVERS=()
    [ "$NAME" != MyProject ] || return 0
    destructive_guard || return 1
    for d in src/backend/"$NAME".* src/backend/tests/"$NAME".*; do
        [ -d "$d" ] && [ ! -L "$d" ] || continue
        while IFS= read -r -d '' sub; do
            rm -rf -- "$sub" >>"$LOG" 2>&1
            log_line "remove ${sub#./}"
        done < <(find "./$d" -type d \( -name bin -o -name obj -o -name TestResults \) -prune -print0 2>>"$LOG")
        find "./$d" -type d -empty -delete 2>>"$LOG"
        if [ -e "$d" ]; then
            while IFS= read -r -d '' f; do
                LEFTOVERS+=("${f#./}")
            done < <(find "./$d" ! -type d -print0 2>>"$LOG")
        fi
    done
    return 0
}

dotnet_shutdown() {
    local pid ticks=0
    log_line '$ dotnet build-server shutdown'
    (
        export DOTNET_NOLOGO=1
        exec dotnet build-server shutdown
    ) >>"$LOG" 2>&1 </dev/null &
    pid=$!
    while kill -0 "$pid" 2>/dev/null && [ "$ticks" -lt 150 ]; do
        sleep 0.2
        ticks=$((ticks + 1))
    done
    if kill -0 "$pid" 2>/dev/null; then
        kill -KILL "$pid" 2>/dev/null
        log_line 'dotnet build-server shutdown timed out (ignored)'
    fi
    wait "$pid" 2>/dev/null
}

# Automatic rollback (8.2). Sets ROLLBACK_OK.
rollback() {
    local rc head st f
    ROLLBACK_OK=0
    trap '' INT TERM HUP
    out ''
    out 'Rolling back (Ctrl+C is ignored until this finishes)...'
    log_line ''
    log_line "==> rollback at $(timestamp)"
    terminate_child
    if ! destructive_guard; then
        rollback_failed "$GUARD_REASON"
        return 1
    fi
    if [ "$DOTNET_RAN" = 1 ]; then
        dotnet_shutdown
    fi
    log_line "\$ git reset --hard -q $START_SHA"
    GIT_TERMINAL_PROMPT=0 git reset --hard -q "$START_SHA" >>"$LOG" 2>&1 </dev/null
    rc=$?
    if [ "$rc" -ne 0 ]; then
        rollback_failed "git reset exited with $rc"
        return 1
    fi
    destructive_guard || {
        rollback_failed "$GUARD_REASON"
        return 1
    }
    log_line '$ git clean -fd -q'
    GIT_TERMINAL_PROMPT=0 git clean -fd -q >>"$LOG" 2>&1 </dev/null
    rc=$?
    if [ "$rc" -ne 0 ]; then
        rollback_failed "git clean exited with $rc"
        return 1
    fi
    if ! remove_renamed_leftovers; then
        rollback_failed "$GUARD_REASON"
        return 1
    fi
    head=$(git rev-parse HEAD 2>/dev/null)
    if [ "$head" != "$START_SHA" ]; then
        rollback_failed 'HEAD does not match the start commit after the reset'
        return 1
    fi
    if ! st=$(git status --porcelain --untracked-files=normal 2>/dev/null) || [ -n "$st" ]; then
        rollback_failed 'the working tree is not clean after the reset'
        return 1
    fi
    glyph_line ok "Rolled back: the project is exactly as it was before init (HEAD ${START_SHA:0:7})."
    if [ "$CREATED_REPO" = 1 ]; then
        out '  The git repository and its baseline commit were kept, so a rerun works the same way.'
    fi
    if [ ${#LEFTOVERS[@]} -gt 0 ]; then
        glyph_line warn 'Left in place (ignored files that were inside renamed folders):'
        for f in "${LEFTOVERS[@]}"; do
            out "      $f"
            log_line "left in place: $f"
        done
    fi
    log_line 'rollback complete'
    ROLLBACK_OK=1
    return 0
}

retry_command() {
    RETRY="./init.sh --name $NAME --port $PORT --email $EMAIL --yes"
    [ "$WORKSPACES" = multiple ] && RETRY="$RETRY --multitenancy"
    [ "$NO_MIGRATION" = 1 ] && RETRY="$RETRY --no-migration"
    [ "$NO_BUILD" = 1 ] && RETRY="$RETRY --no-build"
    [ "$NO_COMMIT" = 1 ] && RETRY="$RETRY --no-commit"
    [ "$NO_ASPIRE" = 1 ] && RETRY="$RETRY --no-aspire"
    [ "$KEEP" = 1 ] && RETRY="$RETRY --keep-on-failure"
    return 0
}

print_retry_lines() {
    retry_command
    if [ "$PASSWORD" != "$DEFAULT_PASSWORD" ]; then
        out "  export NETROCK_INIT_PASSWORD='<your password>'"
    fi
    out "  $RETRY"
}

print_keep_block() {
    local done_list='' t
    for t in ${COMPLETED[@]+"${COMPLETED[@]}"}; do
        done_list="${done_list:+$done_list, }$t"
    done
    out ''
    out 'Left the project as it is (--keep-on-failure). It is half-initialized:'
    out "  completed: ${done_list:-none}"
    out "  failed:    $CUR_TITLE"
    out "To roll back, run from $REPO:"
    print_manual_rollback '    '
    out 'Then run init again.'
    print_retry_lines
    log_line 'kept the half-initialized tree (--keep-on-failure)'
}

# Failure or interrupt between step 2 and step 12: rollback or keep, then exit.
handle_failure() {
    local code=$1
    PHASE='failing'
    trap '' INT TERM HUP
    if [ "$KEEP" = 1 ]; then
        print_keep_block
        [ "$code" = 1 ] && out 'Please report this to the template maintainers and attach the log file.'
        finish "$code"
    fi
    rollback
    if [ "$code" = 1 ]; then
        out 'Please report this to the template maintainers and attach the log file.'
    elif [ "$ROLLBACK_OK" = 1 ]; then
        out ''
        out 'To try again after fixing the problem:'
        print_retry_lines
    fi
    finish "$code"
}

# Failure of step 1 (8.5): remove the repository this run created.
baseline_failed() {
    PHASE='failing'
    if [ "$CREATED_REPO" = 1 ] && { [ -e .git ] || [ -L .git ]; }; then
        if [ "$REPO_STATE" = none ] && [ -n "$NAME" ] && validate_name "$NAME" && [ "$(pwd -P)" = "$REPO" ] && [ -d .git ] && [ ! -L .git ]; then
            rm -rf -- .git
            log_line 'removed the repository created by this run'
            out 'Removed the git repository this run created. Nothing else was changed.'
        else
            out "Could not remove the git repository this run created: delete $REPO/.git by hand."
        fi
    fi
    if [ "$1" = 11 ]; then
        out 'Fix: check git user.name/user.email and your signing setup, then run init again.'
    fi
    finish "$1"
}

print_commit_failure() {
    out ''
    out 'Your project is initialized but not committed: git commit failed.'
    out 'Fix the cause (for example unlock your signing key), then run:'
    out '  git add -A'
    out "  git commit -m \"chore: initialize $NAME from the NETrock template\""
}

# ---------------------------------------------------------------------------
# Execute steps (1.2, 9, 10)
# ---------------------------------------------------------------------------

step_baseline() {
    step_begin 1
    if [ "$REPO_STATE" = none ]; then
        # Only a .git that did not exist before this run may ever be deleted (16.8).
        if [ -e .git ] || [ -L .git ]; then
            problem 'a .git appeared in this folder after preflight: init will not touch it'
            step_fail_line
            out ''
            out '  Problems:'
            out "    ${PROBLEMS[0]}"
            out "  Full log: $LOG"
            PHASE='failing'
            finish 11
        fi
        CREATED_REPO=1
        if ! run_step_command git git init; then
            fail_command_step
            baseline_failed 11
        fi
    fi
    if ! run_step_command git git add -A; then
        fail_command_step
        baseline_failed 11
    fi
    if ! run_step_command git git commit -m 'chore: import NETrock template'; then
        fail_command_step
        baseline_failed 11
    fi
    START_SHA=$(git rev-parse HEAD 2>/dev/null)
    BRANCH=$(git symbolic-ref --short -q HEAD 2>/dev/null)
    BASELINE_SHA=${START_SHA:0:7}
    log_line "baseline: $START_SHA"
    step_ok
}

step_identity() {
    local src rel dir err line
    step_begin 2
    if [ ! -d "$OVERLAY_DIR" ]; then
        problem "$OVERLAY_DIR: not found"
    else
        while IFS= read -r -d '' src; do
            rel=${src#"$OVERLAY_DIR"/}
            dir=$(dirname -- "$rel")
            if [ ! -d "$dir" ] && ! err=$(mkdir -p -- "$dir" 2>&1); then
                problem "$rel: $err"
                continue
            fi
            if [ -e "$rel" ]; then
                if ! err=$(cat -- "$src" 2>&1 >"./$rel"); then
                    problem "$rel: ${err:-copy failed}"
                    continue
                fi
            elif ! err=$(cp -- "$src" "./$rel" 2>&1); then
                problem "$rel: ${err:-copy failed}"
                continue
            fi
            log_line "copy $rel"
        done < <(find "$OVERLAY_DIR" -type f -print0 2>/dev/null)
    fi
    if [ ! -f "$REMOVE_LIST" ]; then
        problem "$REMOVE_LIST: not found"
    else
        collect_remove_list
        for line in ${REMOVE_PATHS[@]+"${REMOVE_PATHS[@]}"}; do
            case $line in
                /* | ../* | */../* | *'/..' | '..')
                    problem "$line: not a path inside the project"
                    continue
                    ;;
            esac
            if [ ! -e "$line" ] && [ ! -L "$line" ]; then
                problem "$line: listed in $REMOVE_LIST but not found"
                continue
            fi
            if ! err=$(rm -f -- "./$line" 2>&1); then
                problem "$line: ${err:-remove failed}"
                continue
            fi
            log_line "remove $line"
        done
    fi
    [ ${#PROBLEMS[@]} -eq 0 ] || fail_script_step
    step_ok
}

step_rename() {
    local f i old new err
    step_begin 3
    if ! priv_dir_create; then
        problem 'could not create a private temp directory'
        fail_script_step
    fi
    if ! scan_files 0 MyProject myproject; then
        problem 'searching the files failed (see the log)'
        fail_script_step
    fi
    for f in ${SCAN_FILES[@]+"${SCAN_FILES[@]}"}; do
        rewrite_file "$f" -e "s/myproject/$NAME_LOWER/g" -e "s/MyProject/$NAME/g" || continue
        [ "$REWRITE_CHANGED" = 1 ] && log_line "edit $f"
    done
    priv_dir_remove
    [ ${#PROBLEMS[@]} -eq 0 ] || fail_script_step

    if ! collect_rename_plan; then
        problem 'listing the files failed (see the log)'
        fail_script_step
    fi
    i=0
    while [ "$i" -lt ${#RENAME_OLD[@]} ]; do
        old=${RENAME_OLD[$i]}
        new=${RENAME_NEW[$i]}
        i=$((i + 1))
        if [ -e "$new" ] || [ -L "$new" ]; then
            problem "$old: cannot rename, $new already exists"
            break
        fi
        if ! err=$(mv -- "./$old" "./$new" 2>&1); then
            problem "$old: ${err:-rename failed}"
            break
        fi
        log_line "rename $old -> $new"
    done
    [ ${#PROBLEMS[@]} -eq 0 ] || fail_script_step
    step_ok
}

# 64 characters from A-Za-z0-9 (9.4). Sets SECRET.
# The input is bounded (head -c) so the pipeline ends even when SIGPIPE is ignored,
# which BSD tr would otherwise turn into an endless read of /dev/urandom.
generate_secret() {
    local i chunk
    SECRET=''
    for i in 1 2 3 4; do
        chunk=$(head -c 4096 /dev/urandom 2>/dev/null | LC_ALL=C tr -dc 'A-Za-z0-9')
        SECRET=$SECRET$chunk
        [ ${#SECRET} -lt 64 ] || break
    done
    SECRET=${SECRET:0:64}
    [[ $SECRET =~ ^[A-Za-z0-9]{64}$ ]]
}

# Pipe the development keys to the SDK, keeping them out of argv and the step log.
configure_development_secrets() {
    local jwt oauth
    generate_secret || return 1
    jwt=$SECRET
    generate_secret || return 1
    oauth=$SECRET
    generate_secret || return 1
    printf '{"Authentication:Jwt:Key":"%s","Authentication:ExternalProviders:EncryptionKey":"%s","Assistant:Enabled":"true","Assistant:EncryptionKey":"%s"}' "$jwt" "$oauth" "$SECRET" |
        dotnet user-secrets set --id "netrock-$USER_SECRETS_ID" >/dev/null 2>&1
}

step_configure() {
    local f runtime_password script volume_id keep=SINGLE drop=MULTIPLE
    step_begin 4
    if ! priv_dir_create; then
        problem 'could not create a private temp directory'
        fail_script_step
    fi
    if ! generate_secret; then
        problem 'could not generate a local database password'
        fail_script_step
    fi
    runtime_password=$SECRET
    if ! generate_secret; then
        problem 'could not generate a user secrets ID'
        fail_script_step
    fi
    USER_SECRETS_ID=$SECRET
    volume_id=$(printf '%s' "${USER_SECRETS_ID:0:12}" | tr '[:upper:]' '[:lower:]')
    SECRET=''
    [ "$WORKSPACES" = multiple ] && keep=MULTIPLE drop=SINGLE
    script="$PRIV_DIR/configure.sed"
    # Lines marked for the other workspace mode go first; the selected mode keeps its lines.
    if ! (umask 077 && printf '%s\n' \
        "/[{]INIT_IF_${drop}[}]/d" \
        "s/[{]INIT_IF_${keep}[}]//g" \
        "s/[{]INIT_FRONTEND_PORT[}]/$PORT/g" \
        "s/[{]INIT_DASHBOARD_PORT[}]/$((PORT + 1))/g" \
        "s/[{]INIT_API_PORT[}]/$((PORT + 2))/g" \
        "s/[{]INIT_DB_PORT[}]/$((PORT + 4))/g" \
        "s/[{]INIT_STORAGE_PORT[}]/$((PORT + 5))/g" \
        "s/[{]INIT_SMTP_PORT[}]/$((PORT + 7))/g" \
        "s/[{]INIT_OTLP_PORT[}]/$((PORT + 9))/g" \
        "s/[{]INIT_RESOURCE_SERVICE_PORT[}]/$((PORT + 10))/g" \
        "s/[{]INIT_PROJECT_SLUG[}]/$SLUG/g" \
        "s/[{]INIT_VOLUME_ID[}]/$volume_id/g" \
        "s/[{]INIT_USER_SECRETS_ID[}]/$USER_SECRETS_ID/g" \
        "s/[{]INIT_RUNTIME_DB_PASSWORD[}]/$runtime_password/g" >"$script") 2>/dev/null; then
        problem 'could not write the private sed script'
        fail_script_step
    fi
    runtime_password=''
    if ! scan_files 0 '{INIT_'; then
        problem 'searching the files failed (see the log)'
    else
        for f in ${SCAN_FILES[@]+"${SCAN_FILES[@]}"}; do
            rewrite_file "$f" -f "$script" || continue
            [ "$REWRITE_CHANGED" = 1 ] && log_line "edit $f"
        done
    fi
    priv_dir_remove
    [ ${#PROBLEMS[@]} -eq 0 ] || fail_script_step
    step_ok
}

json_escape() {
    printf '%s' "$1" | LC_ALL=C sed -e 's/\\/\\\\/g' -e 's/"/\\"/g'
}

sed_escape() {
    printf '%s' "$1" | LC_ALL=C sed -e 's/[&/\]/\\&/g'
}

step_seed() {
    local f script targets=()
    step_begin 5
    if ! scan_files 0 '{INIT_SUPERUSER_EMAIL}' '{INIT_SUPERUSER_PASSWORD}'; then
        problem 'searching the files failed (see the log)'
        fail_script_step
    fi
    for f in ${SCAN_FILES[@]+"${SCAN_FILES[@]}"}; do
        case $f in
            *.json) targets+=("$f") ;;
            *) problem "$f: superuser placeholder outside a JSON file is not supported" ;;
        esac
    done
    [ ${#PROBLEMS[@]} -eq 0 ] || fail_script_step
    JSON_EMAIL=$(json_escape "$EMAIL")
    JSON_PASSWORD=$(json_escape "$PASSWORD")
    if [ ${#targets[@]} -gt 0 ]; then
        if ! priv_dir_create; then
            problem 'could not create a private temp directory'
            fail_script_step
        fi
        script="$PRIV_DIR/seed.sed"
        if ! (umask 077 && printf '%s\n' \
            "s/[{]INIT_SUPERUSER_EMAIL[}]/$(sed_escape "$JSON_EMAIL")/g" \
            "s/[{]INIT_SUPERUSER_PASSWORD[}]/$(sed_escape "$JSON_PASSWORD")/g" >"$script") 2>/dev/null; then
            problem 'could not write the private sed script'
            fail_script_step
        fi
        for f in "${targets[@]}"; do
            rewrite_file "$f" -f "$script" || continue
            if [ "$REWRITE_CHANGED" = 1 ]; then
                SEEDED_FILES+=("$f")
                log_line "edit $f (superuser credentials)"
            fi
        done
        priv_dir_remove
    fi
    [ ${#PROBLEMS[@]} -eq 0 ] || fail_script_step
    step_ok
}

step_tool_restore() {
    step_begin 6
    if [ -f src/backend/nuget.config ]; then
        run_step_command dotnet dotnet tool restore --configfile src/backend/nuget.config
    else
        run_step_command dotnet dotnet tool restore
    fi || {
        fail_command_step
        handle_failure 6
    }
    step_ok
}

step_restore() {
    step_begin 7
    run_step_command dotnet dotnet restore "src/backend/$NAME.slnx" || {
        fail_command_step
        handle_failure 6
    }
    step_ok
}

step_build() {
    step_begin 8
    run_step_command dotnet dotnet build "src/backend/$NAME.slnx" -c Release --no-restore || {
        fail_command_step
        handle_failure 7
    }
    step_ok
}

step_migration() {
    local dir="src/backend/$NAME.Infrastructure/Persistence/Migrations" entry
    step_begin 9
    if [ -d "$dir" ]; then
        for entry in "$dir"/* "$dir"/.[!.]* "$dir"/..?*; do
            [ -e "$entry" ] || [ -L "$entry" ] || continue
            rm -rf -- "$entry"
            log_line "remove $entry"
        done
    fi
    run_step_command dotnet dotnet ef migrations add Initial --project "src/backend/$NAME.Infrastructure" \
        --startup-project "src/backend/$NAME.WebApi" --output-dir Persistence/Migrations --configuration Release --no-build || {
        fail_command_step
        handle_failure 8
    }
    step_ok
}

step_tests() {
    step_begin 10
    run_step_command dotnet dotnet test "src/backend/$NAME.slnx" -c Release --no-build || {
        fail_command_step
        handle_failure 9
    }
    step_ok
}

# Returns 0 when the file still contains the token after the seeded values
# are removed in memory (amendment 16.1). The values are never printed.
seeded_file_has() {
    local f=$1 token=$2 content s
    for s in ${SEEDED_FILES[@]+"${SEEDED_FILES[@]}"}; do
        if [ "$s" = "$f" ]; then
            content=$(cat "./$f" 2>/dev/null)
            [ -n "$JSON_EMAIL" ] && content=${content//"$JSON_EMAIL"/}
            [ -n "$JSON_PASSWORD" ] && content=${content//"$JSON_PASSWORD"/}
            case $content in *"$token"*) return 0 ;; esac
            return 1
        fi
    done
    return 0
}

step_verify() {
    local f i base stale='' n check_upper=0 check_lower=0 placeholders=() stale_list=() links=''
    step_begin 11
    if ! scan_files 1 '{INIT_'; then
        problem 'searching the files failed (see the log)'
        fail_script_step 10
    fi
    placeholders=(${SCAN_FILES[@]+"${SCAN_FILES[@]}"})

    if [ "$NAME" != MyProject ]; then
        case $NAME in *MyProject*) ;; *) check_upper=1 ;; esac
        case $NAME_LOWER in *myproject*) ;; *) check_lower=1 ;; esac
    fi
    if [ "$check_upper" = 1 ]; then
        scan_files 1 MyProject || problem 'searching the files failed (see the log)'
        for f in ${SCAN_FILES[@]+"${SCAN_FILES[@]}"}; do
            seeded_file_has "$f" MyProject && stale="$stale$f$NL"
        done
    fi
    if [ "$check_lower" = 1 ]; then
        scan_files 1 myproject || problem 'searching the files failed (see the log)'
        for f in ${SCAN_FILES[@]+"${SCAN_FILES[@]}"}; do
            case "$NL$stale" in *"$NL$f$NL"*) continue ;; esac
            seeded_file_has "$f" myproject && stale="$stale$f$NL"
        done
    fi
    if [ "$check_upper" = 1 ] || [ "$check_lower" = 1 ]; then
        collect_rename_plan || problem 'listing the files failed (see the log)'
        i=0
        while [ "$i" -lt ${#RENAME_OLD[@]} ]; do
            f=${RENAME_OLD[$i]}
            base=${f##*/}
            i=$((i + 1))
            case "$NL$stale" in *"$NL$f$NL"*) continue ;; esac
            case $check_upper:$base in 1:*MyProject*) stale="$stale$f$NL"; continue ;; esac
            case $check_lower:$base in 1:*myproject*) stale="$stale$f$NL" ;; esac
        done
    fi
    [ ${#PROBLEMS[@]} -eq 0 ] || fail_script_step 10
    while IFS= read -r f; do
        [ -n "$f" ] && stale_list+=("$f")
    done < <(printf '%s' "$stale")

    if [ ${#placeholders[@]} -gt 0 ] || [ ${#stale_list[@]} -gt 0 ]; then
        step_fail_line
        if [ ${#placeholders[@]} -gt 0 ]; then
            out ''
            out "  {INIT_ placeholders remain in ${#placeholders[@]} file(s):"
            for f in "${placeholders[@]}"; do
                out "    $f"
                log_line "placeholder left: $f"
            done
            out '  This is a bug in the template, not in your input.'
        fi
        if [ ${#stale_list[@]} -gt 0 ]; then
            out ''
            out "  Stale MyProject references remain in ${#stale_list[@]} file(s):"
            for f in "${stale_list[@]}"; do
                out "    $f"
                log_line "stale reference: $f"
            done
            out '  This is a bug in the template, not in your input.'
        fi
        out "  Full log: $LOG"
        handle_failure 10
    fi

    # Same markers as the template-identity job in .github/workflows/init-scripts.yml.
    if scan_files 1 'fpindej/netrock' 'discord.gg/' 'pindej.cz'; then
        for f in ${SCAN_FILES[@]+"${SCAN_FILES[@]}"}; do
            links="${links:+$links, }$f"
        done
        [ -n "$links" ] && STEP_WARNINGS+=("Template links remain in: $links")
    fi
    n=${#STEP_WARNINGS[@]}
    log_line "verification passed ($n warning(s))"
    step_ok
}

step_cleanup() {
    local p dir f err
    step_begin 12
    for p in "${CLEANUP_PATHS[@]}"; do
        case $p in
            'docs/sessions/2*.md')
                for f in docs/sessions/2*.md; do
                    [ -f "$f" ] || continue
                    if err=$(rm -f -- "./$f" 2>&1); then
                        log_line "remove $f"
                    else
                        problem "$f: ${err:-remove failed}"
                    fi
                done
                ;;
            */)
                dir=${p%/}
                if [ -d "$dir" ] && [ ! -L "$dir" ]; then
                    if err=$(rm -rf -- "./$dir" 2>&1); then
                        log_line "remove $p"
                    else
                        problem "$p: ${err:-remove failed}"
                    fi
                elif [ "${REQUIRED_CLEANUP#* "$p" }" != "$REQUIRED_CLEANUP" ]; then
                    problem "$p: not found"
                else
                    log_line "skip $p (not found)"
                fi
                ;;
            *)
                if [ -f "$p" ] || [ -L "$p" ]; then
                    if err=$(rm -f -- "./$p" 2>&1); then
                        log_line "remove $p"
                    else
                        problem "$p: ${err:-remove failed}"
                    fi
                elif [ "${REQUIRED_CLEANUP#* "$p" }" != "$REQUIRED_CLEANUP" ]; then
                    problem "$p: not found"
                else
                    log_line "skip $p (not found)"
                fi
                ;;
        esac
    done
    [ ${#PROBLEMS[@]} -eq 0 ] || fail_script_step
    step_ok
}

step_commit() {
    PHASE='commit'
    step_begin 13
    if ! run_step_command git git add -A || ! run_step_command git git commit -m "chore: initialize $NAME from the NETrock template"; then
        fail_command_step
        print_commit_failure
        finish 11
    fi
    COMMIT_SHA=$(git rev-parse --short=7 HEAD 2>/dev/null)
    step_ok
}

execute() {
    local id
    create_log
    out ''
    out "Initializing (log: $LOG)"
    PHASE='exec'
    EXEC_START=$SECONDS
    for id in "${STEP_IDS[@]}"; do
        case $id in
            1) step_baseline ;;
            2) step_identity ;;
            3) step_rename ;;
            4) step_configure ;;
            5) step_seed ;;
            6) step_tool_restore ;;
            7) step_restore ;;
            8) step_build ;;
            9) step_migration ;;
            10) step_tests ;;
            11) step_verify ;;
            12) step_cleanup ;;
            13) step_commit ;;
        esac
    done
    PHASE='done'
}

# ---------------------------------------------------------------------------
# Summary and Aspire offer (11)
# ---------------------------------------------------------------------------

print_summary() {
    local pad
    fmt_duration $((SECONDS - EXEC_START))
    out ''
    glyph_line ok "$NAME is ready (initialized in $DUR)"
    out ''
    out 'Created'
    field 'Solution' "src/backend/$NAME.slnx"
    if [ "$NO_MIGRATION" = 1 ]; then
        field 'Migration' 'skipped (--no-migration)'
    else
        field 'Migration' "src/backend/$NAME.Infrastructure/Persistence/Migrations (Initial)"
    fi
    if [ "$NO_BUILD" = 1 ]; then
        field 'Tests' 'skipped (--no-build)'
    else
        field 'Tests' 'passed'
    fi
    pad='Commit'
    if [ -n "$BASELINE_SHA" ]; then
        field "$pad" "$BASELINE_SHA chore: import NETrock template"
        pad=''
    fi
    if [ "$NO_COMMIT" = 1 ]; then
        field "$pad" 'not committed (--no-commit): review with git status, then commit'
    else
        field "$pad" "$COMMIT_SHA chore: initialize $NAME from the NETrock template"
    fi
    workspaces_text
    field 'Workspaces' "$WORKSPACES_TEXT"
    out ''
    out 'Start the app (Docker must be running)'
    out "  dotnet run --project src/backend/$NAME.AppHost"
    out ''
    out 'Then open'
    out "  Frontend          http://localhost:$PORT"
    out "  API reference     http://localhost:$((PORT + 2))/scalar"
    out "  MailPit           http://localhost:$((PORT + 8))"
    out "  pgAdmin           http://localhost:$((PORT + 3))"
    out "  Aspire dashboard  https://localhost:$((PORT + 1)) (sign-in link is printed in the console)"
    out ''
    out "Dev-only login (seeded from src/backend/$NAME.WebApi/appsettings.Development.json;"
    out 'never use it outside local development)'
    out "  Email      $EMAIL"
    if [ "$PASSWORD" = "$DEFAULT_PASSWORD" ]; then
        out "  Password   $PASSWORD"
    else
        out '  Password   (as entered)'
    fi
    out ''
    out 'Next'
    out '  docs/development.md       daily workflow and debugging'
    out '  docs/architecture.md      how the layers fit together'
    out '  docs/before-you-ship.md   checklist before any deployment'
    out '  CLAUDE.md                 conventions (also used by Claude Code)'
    out ''
    out "Log: $LOG"
}

offer_aspire() {
    local ans
    [ "$ASPIRE_OFFER" = 1 ] || return 0
    if ! docker_version; then
        out 'Docker is not running. Start it, then run the command above.'
        return 0
    fi
    out ''
    while :; do
        IFS= read -r -p 'Start the app now? [Y/n] ' ans || {
            printf '\n'
            return 0
        }
        if is_blank "$ans"; then
            break
        fi
        case $(to_lower "$ans") in
            y | yes) break ;;
            n | no) return 0 ;;
        esac
        out '  Please answer y or n.'
    done
    out 'Starting Aspire (Ctrl+C stops it)...'
    PHASE='aspire'
    # A no-op handler, not an ignored signal: children do not inherit it, so
    # Ctrl+C still reaches and stops the AppHost (amendment 16.7).
    trap : INT
    dotnet run --project "src/backend/$NAME.AppHost"
    return 0
}

# ---------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------

main() {
    init_data
    init_state
    trap on_signal INT TERM HUP
    trap on_exit EXIT
    parse_args "$@"
    validate_flag_values
    decide_modes
    enter_repo
    setup_output
    check_environment
    prompt_inputs
    derive_name_values
    check_inputs
    print_plan
    if [ "$DRY_RUN" = 1 ]; then
        out ''
        out 'Dry run complete. Nothing was changed.'
        finish 0
    fi
    confirm_plan
    execute
    if configure_development_secrets; then
        out 'Development assistant ready for setup in Platform > Assistant. Chat is off.'
    else
        out 'Could not save development User Secrets. Local authentication uses development defaults and the assistant stays off. See docs/development.md.'
    fi
    SECRET=''
    print_summary
    offer_aspire
    finish 0
}

main "$@"
