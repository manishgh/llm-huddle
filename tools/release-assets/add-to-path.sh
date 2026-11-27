#!/bin/sh
set -eu
opt_in=false
dry_run=false
shell_name=${SHELL:-sh}
shell_name=${shell_name##*/}
while [ "$#" -gt 0 ]; do
    case "$1" in
        --add-to-path) opt_in=true ;;
        --dry-run) dry_run=true ;;
        --shell) shift; shell_name=${1:?Choose bash, zsh or sh} ;;
        *) printf '%s\n' 'Usage: sh ./add-to-path.sh --add-to-path [--shell bash|zsh|sh] [--dry-run]' >&2; exit 2 ;;
    esac
    shift
done
if [ "$opt_in" != true ]; then
    printf '%s\n' 'Opt in with: sh ./add-to-path.sh --add-to-path' 'Keep the extracted directory in its permanent location first.'
    exit 0
fi
directory=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd -P)
case "$directory" in *:*) printf '%s\n' 'A directory containing a colon cannot be represented safely in PATH.' >&2; exit 1 ;; esac
case "$directory" in *'
'*) printf '%s\n' 'A directory containing a newline cannot be added safely to a shell profile.' >&2; exit 1 ;; esac
case "$shell_name" in
    zsh) profile=$HOME/.zshrc ;;
    bash) if [ "$(uname -s)" = Darwin ]; then profile=$HOME/.bash_profile; else profile=$HOME/.bashrc; fi ;;
    sh|dash) profile=$HOME/.profile ;;
    *) printf '%s\n' 'Select a supported profile with --shell bash, --shell zsh or --shell sh.' >&2; exit 2 ;;
esac
marker="# llm-huddle PATH directory: $directory"
if [ -f "$profile" ] && grep -Fqx "$marker" "$profile"; then
    printf '%s\n' 'This directory is already configured in your shell profile.'
    exit 0
fi
if [ -f "$profile" ] && grep -Fq '# >>> llm-huddle PATH >>>' "$profile"; then
    printf '%s\n' "An earlier llm-huddle PATH block exists in $profile. Remove that block before choosing a different install directory." >&2
    exit 1
fi
if [ "$dry_run" = true ]; then printf 'Would add %s to %s; no files changed.\n' "$directory" "$profile"; exit 0; fi
quoted=$(printf '%s' "$directory" | sed "s/'/'\\\\''/g")
if [ -f "$profile" ]; then
    backup=$profile.llm-huddle-backup
    if [ ! -e "$backup" ]; then cp -p "$profile" "$backup"; fi
fi
umask 077
{
    printf '\n%s\n%s\n' '# >>> llm-huddle PATH >>>' "$marker"
    printf "_llm_huddle_bin='%s'\n" "$quoted"
    printf '%s\n' 'case ":${PATH-}:" in' '  *":$_llm_huddle_bin:"*) ;;' '  *) PATH="$_llm_huddle_bin${PATH:+:$PATH}"; export PATH ;;' 'esac' 'unset _llm_huddle_bin' '# <<< llm-huddle PATH <<<'
} >> "$profile"
printf 'Added to %s. Open a new terminal to use llm-huddle by name.\n' "$profile"
