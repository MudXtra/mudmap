# The Q6 runbook helper (DESIGN-B r3.4 G1 and G2, r3.5 H1 to H3, r3.6 J1). Documentation code: never installed. The
# operator sources it in a new bash (`source tools/tablegen/q6-runbook.sh`) after a Q6 run and calls:
#   q6_watch "<start date time>" "<now date time>"   prints ok or stop (the watch table, DEPLOY-CHECKLIST.md)
#   q6_end_check                                     prints clean or not clean (exit 0 / 1)
#   q6_cleanup                                       the bounded cleanup and, if needed, the timers disabled and reported
# Every systemctl call is a bounded client call (timeout --kill-after=5 30); no step signals a PID; production runs with
# PATH=/usr/bin:/bin set here. Tests run the same function bodies through q6__end_check_with and q6__cleanup_with, whose
# arguments (a PATH and the pause) are parameters of the test harness, not variables production reads.

# ---- the watch rule (r3.4 G1) -----------------------------------------------------------------------------------------
# Inputs are "YYYY-MM-DD HH:MM:SS" (America/Chicago, as Q6 prints them). stop when the wall clock shows another date, a
# time after 21:15 on the start date, a time before the start, or more than 15 minutes after the start.
q6_watch() {
  local s=$1 n=$2 sd sh sm ss nd nh nm ns st nt
  [[ $s =~ ^([0-9]{4}-[0-9]{2}-[0-9]{2})\ ([0-9]{2}):([0-9]{2}):([0-9]{2})$ ]] || { echo stop; return 0; }
  sd=${BASH_REMATCH[1]} sh=${BASH_REMATCH[2]} sm=${BASH_REMATCH[3]} ss=${BASH_REMATCH[4]}
  [[ $n =~ ^([0-9]{4}-[0-9]{2}-[0-9]{2})\ ([0-9]{2}):([0-9]{2}):([0-9]{2})$ ]] || { echo stop; return 0; }
  nd=${BASH_REMATCH[1]} nh=${BASH_REMATCH[2]} nm=${BASH_REMATCH[3]} ns=${BASH_REMATCH[4]}
  st=$(( 10#$sh * 3600 + 10#$sm * 60 + 10#$ss )); nt=$(( 10#$nh * 3600 + 10#$nm * 60 + 10#$ns ))
  if [[ $nd != "$sd" ]] || (( nt > 21 * 3600 + 15 * 60 || nt < st || nt - st > 15 * 60 )); then echo stop; else echo ok; fi
}

# ---- one bounded manager call -------------------------------------------------------------------------------------------
# Sets Q6_RC (the client's status), Q6_CAPTURED (1 only when the capture substitution, od and tr all exited 0 and Q6_HEX is
# lowercase hex of even length), Q6_HEX (the output byte for byte, as lowercase hex), Q6_DECODED (1 only when every step
# of the text decode, its substitutions and writes included, exited 0), Q6_OUT
# (the output as text, for the report and the unit names; empty unless decoded) and Q6_TIMED (1 when the client timed
# out: 124, or 137 after the kill), and appends the exact command, status and output to Q6_REPORT. Q6_HEX and Q6_OUT
# mean nothing unless Q6_CAPTURED and Q6_DECODED say so: a failed capture is not an empty output.
q6__call() {
  # The output is hex-encoded inside the substitution, so neither its trailing newlines nor a NUL byte can be dropped
  # before r3.6 J1 compares it exactly (Q6_HEX). Q6_OUT is the text form; a NUL is shown as \0 there.
  local raw raw_rc od_rc tr_rc s dec
  raw=$(timeout --kill-after=5 30 systemctl --user "$@" 2>&1 | od -An -v -tx1 | tr -d ' \n'; printf ' %s' "${PIPESTATUS[@]}")
  raw_rc=$?
  if [[ $raw =~ \ ([0-9]+)\ ([0-9]+)\ ([0-9]+)$ ]]; then
    Q6_RC=${BASH_REMATCH[1]} od_rc=${BASH_REMATCH[2]} tr_rc=${BASH_REMATCH[3]} Q6_HEX=${raw%"${BASH_REMATCH[0]}"}
  else
    Q6_RC=255 od_rc=255 tr_rc=255 Q6_HEX=""  # not expected (the printf always runs); never read as status 0
  fi
  Q6_CAPTURED=0 Q6_DECODED=0 Q6_OUT=""
  if (( raw_rc == 0 && od_rc == 0 && tr_rc == 0 )) && [[ $Q6_HEX =~ ^([0-9a-f][0-9a-f])*$ ]]; then Q6_CAPTURED=1; else Q6_HEX=""; fi
  if (( Q6_CAPTURED )); then
    if dec=$(printf '%s' "$Q6_HEX" | sed 's/../\\x&/g; s/\\x00/\\x5c\\x30/g'; s="${PIPESTATUS[*]}"; printf ' %s' "${s// /}") &&
       [[ ${dec##* } == 00 ]] && dec=$(printf '%b' "${dec% *}" && printf x); then
      Q6_OUT=${dec%x} Q6_DECODED=1
    fi
  fi
  Q6_TIMED=0; if (( Q6_RC == 124 || Q6_RC == 137 )); then Q6_TIMED=1; fi
  Q6_REPORT+="\$ systemctl --user $*"$'\n'"  exit $Q6_RC$( ((Q6_TIMED)) && echo ' (timed out)')"$'\n'
  if (( ! Q6_CAPTURED )); then
    Q6_REPORT+="  output not captured (od exit $od_rc, tr exit $tr_rc, capture exit $raw_rc)"$'\n'
  elif (( ! Q6_DECODED )); then
    Q6_REPORT+="  output not decoded ($(( ${#Q6_HEX} / 2 )) bytes)"$'\n'
  fi
  [[ -n $Q6_OUT ]] && Q6_REPORT+="$(printf '%s' "$Q6_OUT" | sed 's/^/  | /')"$'\n'
  return 0
}

# ---- the end check (r3.4 G2, r3.6 J1) ----------------------------------------------------------------------------------
# clean: list-units exited 0 and its output was captured and is empty. Anything else is not clean (a failure, a timeout
# or a failed capture included). Q6_UNITS keeps the unit names of the last end check that RETURNED (exit 0) with its
# output captured and decoded: a later failed, timed-out or uncaptured check, or a failed name list, does not clear them.
q6__end_check_with() {
  local PATH=$1 names
  q6__call list-units --all --plain --no-legend --no-pager 'mm-q6-*'
  if (( Q6_RC == 0 && Q6_CAPTURED )); then
    [[ -z $Q6_HEX ]] && { Q6_UNITS=""; return 0; }
    if (( Q6_DECODED )) && names=$(printf '%s' "$Q6_OUT" | awk 'NF {print $1}'; [[ ${PIPESTATUS[*]} == "0 0" ]]); then Q6_UNITS=$names; fi
  fi
  return 1
}

q6_end_check() {
  Q6_REPORT="" Q6_UNITS=""
  if q6__end_check_with /usr/bin:/bin; then echo clean; return 0; fi
  echo "not clean"; printf '%s' "$Q6_REPORT"
  return 1
}

# ---- the cleanup (r3.5 H1 with r3.6 J1) ---------------------------------------------------------------------------------
# The exact bytes "disabled\ndisabled\n", hex as Q6_HEX holds them.
Q6_DISABLED_TWICE=64697361626c65640a64697361626c65640a
q6__cleanup_with() {
  local PATH=$1 pause=$2 statement disable_rc is_rc is_hex is_timed is_captured
  Q6_REPORT="" Q6_UNITS=""
  # A. Stop.
  q6__call --no-block stop 'mm-q6-*'
  if (( Q6_RC == 0 )); then
    sleep "$pause"
    if q6__end_check_with "$PATH"; then echo "Q6 cleanup: clean after step A"; printf '%s' "$Q6_REPORT"; return 0; fi
    if (( Q6_RC == 0 )); then
      # B. Kill (reset-failed is informational: a glob that matches nothing may exit non-zero).
      q6__call reset-failed 'mm-q6-*'
      q6__call --no-block kill --signal=KILL 'mm-q6-*'
      if (( Q6_RC == 0 )); then
        sleep "$pause"
        if q6__end_check_with "$PATH"; then echo "Q6 cleanup: clean after step B"; printf '%s' "$Q6_REPORT"; return 0; fi
      fi
    fi
  fi
  # D. Disable the timers and report, whatever happened above.
  local units=$Q6_UNITS
  q6__call disable --now mudmaps-tablegen.timer mudmaps-tablegen-next.timer; disable_rc=$Q6_RC
  q6__call is-enabled mudmaps-tablegen.timer mudmaps-tablegen-next.timer
  is_rc=$Q6_RC is_hex=$Q6_HEX is_timed=$Q6_TIMED is_captured=$Q6_CAPTURED
  if (( is_timed )); then
    statement="timer state unknown: the user manager did not answer; the next 03:30 start may still happen"
  elif (( is_rc == 0 || is_rc == 1 )) && (( is_captured )) && [[ $is_hex == "$Q6_DISABLED_TWICE" ]]; then
    statement="timers disabled and confirmed"
  else
    statement="timer disable returned but not confirmed"
  fi
  echo "$statement"
  echo "Q6 cleanup: not clean; step D (disable exit $disable_rc; is-enabled exit $is_rc)"
  [[ -n $units ]] && echo "units in the last end check: $(echo $units)"
  printf '%s' "$Q6_REPORT"
  # Diagnostics after the essential report, each bounded; never a gate (r3.5 H3).
  local u n=0
  for u in $units; do
    (( n++ >= 5 )) && break
    echo "\$ systemctl --user status --no-pager --lines=0 $u"
    timeout --kill-after=5 30 systemctl --user status --no-pager --lines=0 "$u" 2>&1 | sed 's/^/  | /'
    echo "  exit ${PIPESTATUS[0]}"
  done
  return 1
}

q6_cleanup() { q6__cleanup_with /usr/bin:/bin 15; }
