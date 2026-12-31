#!/usr/bin/env bash
#
# The SQL Server test container, started in the background so that restore and build run while
# the image is pulled and the server boots.
#
#   mssql.sh start   returns at once
#   mssql.sh wait    returns 0 once the server answers a query, and fails the job otherwise
#
# It replaces a `services:` entry, which failed the job by itself when the container did not come
# up. `wait` has to do that now: every way of not getting an answer exits 1.
set -uo pipefail

: "${RUNNER_TEMP:?}"
log="$RUNNER_TEMP/mssql-start.log"
result="$RUNNER_TEMP/mssql-start.status"

fail() {
    echo "::error::SQL Server did not come up: $1"
    echo "--- docker run"
    cat "$log"
    echo "--- container log"
    docker logs --tail 50 mssql 2>&1
    exit 1
}

case "${1:-}" in
start)
    : "${MSSQL_IMAGE:?}" "${GITHUB_ENV:?}"
    # A password per run, handed to the later steps. The fixed prefix satisfies the server's
    # complexity policy whatever the random part turns out to be.
    MSSQL_SA_PASSWORD="Ci9-$(od -An -N12 -tx1 /dev/urandom | tr -d ' \n')"
    export MSSQL_SA_PASSWORD
    echo "MSSQL_SA_PASSWORD=$MSSQL_SA_PASSWORD" >> "$GITHUB_ENV"
    rm -f "$result"
    # The exit status goes to a file because nothing else can report it to a later step.
    nohup bash -c 'docker run --detach --name mssql --publish 1433:1433 \
        --env ACCEPT_EULA=Y --env MSSQL_PID=Developer --env MSSQL_SA_PASSWORD "$MSSQL_IMAGE"
        echo $? > "$1"' _ "$result" > "$log" 2>&1 &
    ;;
wait)
    # The sqlcmd path is version-specific and was read out of the pinned image tag. -C trusts the
    # self-signed certificate. The password travels in the environment, not on a command line.
    export SQLCMDPASSWORD="${MSSQL_SA_PASSWORD:?}"
    deadline=$((SECONDS + 240))
    while true; do
        if [ -s "$result" ]; then
            [ "$(cat "$result")" = 0 ] || fail "docker run failed"
            [ "$(docker inspect --format '{{.State.Running}}' mssql)" = true ] || fail "the container stopped"
            if timeout 15 docker exec --env SQLCMDPASSWORD mssql \
                /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b -l 2 -Q 'SELECT 1' > /dev/null 2>&1; then
                echo "SQL Server answered after waiting ${SECONDS} s."
                exit 0
            fi
        fi
        [ "$SECONDS" -lt "$deadline" ] || fail "no answer within 240 s"
        sleep 1
    done
    ;;
*)
    echo "usage: mssql.sh start|wait" >&2
    exit 2
    ;;
esac
