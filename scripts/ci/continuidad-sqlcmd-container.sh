#!/usr/bin/env bash
# Use the tools in this run's disposable SQL image; no host package install.
set -euo pipefail
[[ "${GITHUB_ACTIONS:-}" == true && "${RUNNER_ENVIRONMENT:-}" == github-hosted ]] || exit 2
[[ "${GITHUB_REPOSITORY:-}" == GabrielPineda71/xpay-mvp ]] || exit 2
[[ "${GITHUB_REF:-}" == refs/heads/qa/continuidad-financiera-20261130 ]] || exit 2
[[ "${XPAY_CONTINUIDAD_QA_TESTS:-}" == true ]] || exit 2
[[ "${GITHUB_RUN_ID:-}" =~ ^[0-9]+$ && "${GITHUB_RUN_ATTEMPT:-}" =~ ^[0-9]+$ ]] || exit 2
[[ -n "${SQLCMDPASSWORD:-}" ]] || exit 2
qa_container="xpay-continuidad-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}"
[[ "$(docker container inspect "$qa_container" --format '{{ index .Config.Labels "xpay.run" }}')" == "${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}" ]] || exit 2
[[ "$(docker container inspect "$qa_container" --format '{{ index .Config.Labels "xpay.continuidad" }}')" == qa ]] || exit 2

qa_args=()
qa_input=''
while (( $# )); do
  if [[ "$1" == -S ]]; then
    (( $# >= 2 )) && [[ "$2" == 127.0.0.1,1433 ]] || exit 2
    qa_args+=("$1" "$2"); shift 2
  elif [[ "$1" == -d ]]; then
    (( $# >= 2 )) && [[ "$2" == master || "$2" == XPAY_CONTINUIDAD_QA ]] || exit 2
    qa_args+=("$1" "$2"); shift 2
  elif [[ "$1" == -P* ]]; then
    exit 2
  elif [[ "$1" == -i ]]; then
    (( $# >= 2 )) || exit 2
    [[ -z "$qa_input" && -f "$2" && "$2" != -* ]] || exit 2
    qa_input="$2"
    qa_args+=(-i /tmp/xpay-continuidad-input.sql)
    shift 2
  else
    qa_args+=("$1")
    shift
  fi
done
if [[ -n "$qa_input" ]]; then
  docker cp "$qa_input" "$qa_container:/tmp/xpay-continuidad-input.sql"
fi
qa_tool=/opt/mssql-tools18/bin/sqlcmd
if ! docker exec "$qa_container" test -x "$qa_tool"; then
  qa_tool=/opt/mssql-tools/bin/sqlcmd
  docker exec "$qa_container" test -x "$qa_tool"
fi
# Pass the masked, single-run password by environment name, never argv/value.
exec docker exec --env SQLCMDPASSWORD "$qa_container" "$qa_tool" "${qa_args[@]}"
