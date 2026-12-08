# Compatibility

Lokad.Bash implements a non-interactive Bash subset. The default profile follows
the pinned GNU Bash 5.2.21 Linux build. The pinned MSYS build provides a second
reference where its behavior applies. The [conformance catalog][catalog]
records explicit expectations when the references or the managed profile differ.

## Language

| Area | Support |
| --- | --- |
| Commands | Lists, `&&` and `||`, groups, subshells, functions with compound bodies, loops, `case`, conditionals and foreground pipelines. |
| Values | Scalars, sparse indexed arrays, associative arrays, namerefs and positional parameters. |
| Expansion | Quotes, ANSI-C quotes, braces, tilde prefixes, parameters, arithmetic, command substitution, readable process substitution, field splitting, pathname expansion and quote removal. |
| I/O | File redirects, here-documents, here-strings, descriptor duplication, moves, closes and variable allocation. The host supplies the underlying operations. |
| Builtins | Control flow, declarations and inspection, formatting, input, directory navigation, option handling, `source`, `eval`, `exec` and command discovery. |

Source and shell values preserve bytes. LF ends source lines and CR remains
data. Shell operations that require valid UTF-8 check it at conversion.
The host text-file helpers decode UTF-8 with replacement fallback.
Locale-quoted words use their original text. Valid UTF-8 uses invariant
character operations, with byte matching for malformed inputs in shell
patterns. Host metadata and time come from the application.

- Functions use Bash's dynamic scope. Prefix assignments, locals, nameref
  targets and array elements retain their distinct assignment rules.
  Associative key enumeration is in unsigned-byte order. Associative
  compound initializers follow the pinned Linux profile.
- Arithmetic uses wrapping signed 64-bit values. It supports decimal, octal,
  hexadecimal and bases 2 through 64. Reached variable and array values can
  be evaluated as expressions. Short-circuited operands publish no writes.
- `[[ ... ]]` preserves quoting and expands reached operands only. `test` and
  `[` use argument-count precedence and strict signed decimal comparisons.
  Reached file predicates query the host. Syntax and invalid numeric operands
  in `test` and `[` return status 2.
- A word `for` loop expands and snapshots its items before the first iteration.
  Omitting `in` selects the quoted positional arguments. `case` supports
  `;;` to stop, `;&` to enter the next body without matching its patterns and
  `;;&` to resume pattern matching against the original subject.
- Command substitutions strip trailing LF and report and remove NUL.
  `$(<file)` supports the single-file read form. Quoting a here-document
  delimiter disables body expansion. Here-strings expand one scalar and append
  LF. Physical source positions and command-unit effects are covered by the
  parser and reader tests.
- `<(command)` supplies a readable path for a foreground command or input
  redirect through `IReadablePipeHost`. Each substitution streams the
  producer's original bytes through its own pipe. Its path lives through
  the receiving command.

## Shell state and options

Pipelines use fixed `pipefail`. The rightmost failing stage supplies the
pipeline status. `PIPESTATUS` records completed foreground stage statuses
before negation, and later arguments can read that result before publication
of the next command's status. `lastpipe` can run the final foreground stage
in the reached shell.

`errexit` respects tested contexts and the boundaries of functions, readers
and child shells. Command substitutions clear it by default and inherit it
with `inherit_errexit`. The supported trap conditions are `EXIT`, `HUP`, `INT`
and `TERM`. Cancellation and external signals deliver no traps.

| Namespace | Supported settings |
| --- | --- |
| `set` | `allexport`, `braceexpand`, `errexit`, `keyword`, `noexec`, `noglob`, `nounset`, `onecmd`, `verbose`, `xtrace` |
| `shopt` | `assoc_expand_once`, `cdable_vars`, `dotglob`, `execfail`, `extquote`, `failglob`, `globskipdots`, `globstar`, `inherit_errexit`, `lastpipe`, `localvar_inherit`, `nocaseglob`, `nocasematch`, `nullglob`, `patsub_replacement`, `promptvars`, `shift_verbose`, `sourcepath`, `varredir_close`, `xpg_echo` |

`shopt -o` inspects the `set` namespace, including fixed `pipefail`.
`shopt -os name` and `shopt -ou name` change a named mutable `set` option.
Readonly `SHELLOPTS` and `BASHOPTS`
expose supported settings. `SHELLOPTS` follows live state. `BASHOPTS` is
published at startup and after named `shopt` changes, and can lag implicit
`dotglob` changes or `local -` restoration. Explicitly exported lists can
enable recognized options in a fresh hosted launch.

Hosted Bash launch options include the corresponding short pairs for
`a e f k n t u v x B` and named `-o`, `+o`, `-O` and `+O` options. The
host supplies the script or `-c` string and its arguments. Shell state includes
`BASH_VERSION`, readonly `BASH_VERSINFO`, `BASHPID`, `BASH_SUBSHELL`,
`BASH_ARGV0`, `BASH_COMMAND`, `BASH_EXECUTION_STRING`, `LINENO`, `SHLVL`,
`DIRSTACK` and the function call arrays. `set -x` uses `PS4` and can route
output through `BASH_XTRACEFD`. `set -v` reports source reads. `set -t` is
script-file one-command mode.

## Builtin and matcher boundaries

- `echo` consumes leading groups of `n`, `e` and `E` flags. The `xpg_echo`
  option changes the escape default. With escapes enabled, `\c` ends output
  and suppresses LF. `printf` supports byte-oriented formatting, variable and
  count assignments and host-timed date formatting. Output and workspace
  follow live-memory and representation limits.
- `read` supports byte counts, custom delimiters, descriptor selection and
  array destinations. `mapfile` and `readarray` support delimiter, skip,
  count, origin, descriptor and callback options. Input and assignment
  ownership follow the active descriptor and scope. `read -e`, `-i`, `-p`
  and `-s` are accepted without terminal interaction. Timed `read -t`
  is unsupported.
- `cd` uses logical navigation with host-mediated destination resolution.
  `CDPATH`, `cdable_vars`, `pushd`, `popd` and `dirs` use the current stack.
  Physical `cd -P` is outside this profile. `sourcepath` controls whether
  `source` and `.` search `PATH` for an eligible filename.
- Shell brackets support ASCII named classes and single-unit collating symbols
  and equivalence elements. `globstar` enables recursive pathname expansion.
  Extended patterns such as `@(…)` and `!(…)` are unsupported.
- `[[ ... =~ ... ]]` uses .NET regex on valid UTF-8 input, with shell quote
  handling, ASCII named classes, .NET alternation order and UTF-16 matching
  units. A match updates global indexed `BASH_REMATCH`. A miss clears it.
  Invalid or unreached comparisons preserve it. A match timeout or capture
  that splits a supplementary character returns status 2. The match timeout
  is 250 ms and covers matching. Cancellation is checked outside the regex
  call.
- `getopts` keeps its cursor in the variable owner, including a position inside
  a grouped option. The tests retain separate expectations where the pinned
  references differ on option offsets. `hash` uses an empty command cache.
- `compgen -c [prefix]` lists supported keywords, builtins, currently defined
  functions and names enumerated by the host. It filters by a literal byte
  prefix and returns 1 when no names match.

## Host limits and verification

Interactive input, history, completion, aliases, startup files, background
execution, job control, output process substitution `>(command)`, `coproc`, `select`, network
redirection devices, `ulimit`, `umask` and OS signal handling are outside the profile. General
descriptor-path metadata and timed input readiness require host capabilities
outside the current interface. The interpreter consults no ambient filesystem
or process environment.

See the [runtime contracts](RUNTIME.md) for embedding and the
[test guide](TESTING.md) for the pinned references and conformance fixtures.

[catalog]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
