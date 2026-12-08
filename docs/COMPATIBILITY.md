# Compatibility

The non-interactive Bash subset follows pinned GNU Bash 5.2.21 on Linux.
The [conformance catalog][catalog] records differences from the pinned Linux
and MSYS builds.

## Language

| Area | Support |
| --- | --- |
| Commands | Lists, `&&` and `||`, groups, subshells, functions with compound bodies, loops, `case`, conditionals and foreground pipelines. |
| Values | Scalars, sparse indexed arrays, associative arrays, namerefs and positional parameters. |
| Expansion | Quotes, ANSI-C quotes, braces, tilde prefixes, parameters, arithmetic, command substitution, readable process substitution, field splitting, pathname expansion and quote removal. |
| I/O | File redirects, here-documents, here-strings, descriptor duplication, moves, closes and variable allocation. The host supplies the underlying operations. |
| Builtins | Control flow, declarations and inspection, formatting, input, directory navigation, option handling, `source`, `eval`, `exec` and command discovery. |

Source and values preserve bytes. LF ends lines and CR remains data.
Text-only shell operations validate UTF-8 at conversion. Host text-file
helpers use replacement fallback. Locale-quoted words retain their text.
Shell patterns use invariant character operations for valid UTF-8 and byte
matching for malformed input.

- Functions use dynamic scope. Associative keys enumerate in unsigned-byte
  order, and compound initializers follow the pinned Linux profile.
- Arithmetic uses wrapping signed 64-bit values. It supports decimal, octal,
  hexadecimal and bases 2 through 64. Reached variable and array values can
  be evaluated as expressions. Short-circuited operands publish no writes.
- `[[ ... ]]` preserves quoting and expands reached operands only.
  `test` and `[` use argument-count precedence and strict signed decimal
  comparisons. Syntax and invalid numbers return status 2. File predicates
  query the host.
- A word `for` loop expands and snapshots its items before the first iteration.
  Omitting `in` selects the quoted positional arguments. `case` supports
  `;;` to stop, `;&` to enter the next body without matching its patterns and
  `;;&` to resume pattern matching against the original subject.
- Command substitutions strip trailing LF and report and remove NUL.
  `$(<file)` reads a single file. Quoted here-document delimiters disable
  body expansion. Here-strings expand one scalar and append LF.
- `<(command)` uses `IReadablePipeHost` to stream the producer's bytes
  through a path valid for the receiving command. It can appear in words,
  input redirects and conditional operands.

## Shell state and options

Pipelines always apply `pipefail`, so the rightmost failing stage supplies
the status. `set -o pipefail` succeeds. `PIPESTATUS` exposes the completed
foreground stage statuses before negation until the next status publication.
`lastpipe` can run the final foreground stage in the calling shell.

`errexit` respects tested contexts and the boundaries of functions, readers
and child shells. Command substitutions clear it by default and inherit it
with `inherit_errexit`. The supported trap conditions are `EXIT`, `HUP`, `INT`
and `TERM`. Cancellation and external signals deliver no traps.

| Namespace | Supported settings |
| --- | --- |
| `set` | `allexport`, `braceexpand`, `errexit`, `keyword`, `noexec`, `noglob`, `nounset`, `onecmd`, `verbose`, `xtrace` |
| `shopt` | `assoc_expand_once`, `cdable_vars`, `dotglob`, `execfail`, `extquote`, `failglob`, `globskipdots`, `globstar`, `inherit_errexit`, `lastpipe`, `localvar_inherit`, `nocaseglob`, `nocasematch`, `nullglob`, `patsub_replacement`, `promptvars`, `shift_verbose`, `sourcepath`, `varredir_close`, `xpg_echo` |

`shopt -o` inspects `set` options. `shopt -os name` and `shopt -ou name`
change mutable options. Readonly `SHELLOPTS` follows live state. `BASHOPTS`
updates at startup and on named `shopt` changes, and can lag implicit
`dotglob` changes or `local -` restoration. Exported option lists can enable
recognized settings in a fresh hosted launch.

Hosted Bash accepts short option pairs for `a e f k n t u v x B` and named
`-o`, `+o`, `-O` and `+O` options. The host supplies the script or `-c`
string and arguments. Shell state includes
`BASH_VERSION`, readonly `BASH_VERSINFO`, `BASHPID`, `BASH_SUBSHELL`,
`BASH_ARGV0`, `BASH_COMMAND`, `BASH_EXECUTION_STRING`, `LINENO`, `SHLVL`,
`DIRSTACK` and the function call arrays. `set -x` uses `PS4` and can route
output through `BASH_XTRACEFD`. `set -v` reports source reads. `set -t` is
script-file one-command mode.

## Builtin and matcher boundaries

- `echo` consumes leading groups of `n`, `e` and `E` flags. The `xpg_echo`
  option changes the escape default. With escapes enabled, `\c` ends output
  and suppresses LF. `printf` supports byte formatting, variable and count
  assignments and dates from the host clock.
- `read` supports byte counts, custom delimiters, descriptor selection and
  array destinations. `mapfile` and `readarray` support delimiter, skip,
  count, origin, descriptor and callback options. `read -e`, `-i`, `-p`
  and `-s` are accepted without terminal interaction. Timed `read -t`
  is unsupported.
- `cd` uses logical navigation with host-mediated destination resolution.
  `CDPATH`, `cdable_vars`, `pushd`, `popd` and `dirs` use the current stack.
  Physical `cd -P` is outside this profile. `sourcepath` controls whether
  `source` and `.` search `PATH` for an eligible filename.
- Shell brackets support ASCII named classes and single-unit collating symbols
  and equivalence elements. `globstar` enables recursive pathname expansion.
  Extended patterns such as `@(…)` and `!(…)` are unsupported.
- `[[ ... =~ ... ]]` uses .NET regex on valid UTF-8 with shell quoting, ASCII
  named classes and UTF-16 matching units. A match sets global indexed
  `BASH_REMATCH`, a miss clears it, and an invalid or unreached comparison
  preserves it. A 250 ms match timeout or a split supplementary character
  returns status 2. Cancellation is checked outside the regex call.
- `getopts` keeps its cursor in the variable owner, including a position inside
  a grouped option. The tests retain separate expectations where the pinned
  references differ on option offsets. `hash` uses an empty command cache.
- `compgen -c [prefix]` lists supported keywords, builtins, currently defined
  functions and names enumerated by the host. It filters by a literal byte
  prefix and returns 1 when no names match.

## Host limits and verification

The profile excludes interactive input and completion, history, aliases,
startup files, background jobs, job control, `>(command)`, `coproc`,
`select`, network redirections, `ulimit`, `umask` and OS signals. The host
supplies filesystem access and environment. General descriptor-path metadata
and timed input readiness are outside the host interface.

See the [runtime contracts](RUNTIME.md) for embedding and the
[test guide](TESTING.md) for the pinned references and conformance fixtures.

[catalog]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
