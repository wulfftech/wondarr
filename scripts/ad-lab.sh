#!/usr/bin/env bash
# Runs the domain tests against a real domain: Samba in a container, made for the run and removed after it.
#
#   scripts/ad-lab.sh                       # every test in DomainLabTests
#   scripts/ad-lab.sh <a dotnet test filter>
#
# Needs Docker and the .NET SDK on this machine. The network has no way out, the passwords are new each time,
# and nothing is published on the host. The image stays for the next run (docker rmi wondarr-ad-lab).
set -euo pipefail

root="$(git rev-parse --show-toplevel 2>/dev/null || cd "$(dirname "$0")/.." && pwd)"
cd "${root}"
filter="${1:-FullyQualifiedName~DomainLabTests}"
name="wondarr-ad-lab-$$"
work="$(mktemp -d)"

cleanup() {
    docker rm -f "${name}" >/dev/null 2>&1 || true
    docker network rm "${name}" >/dev/null 2>&1 || true
    rm -rf "${work}"
}
trap cleanup EXIT

tests=tests/Wondarr.ActiveDirectory.Tests
docker build -q -t wondarr-ad-lab "${tests}/lab" >/dev/null
dotnet build "${tests}" --nologo -v q

for person in ADMINISTRATOR ALICE BOB CAROL DISABLED MUSTCHANGE EXPIRED NOPREAUTH CROWDED PLANTED VICTIM BYCOMMAND OLDCRYPTO TOOYOUNG JOINER MANAGER; do
    echo "LAB_${person}=Aa1$(od -An -N24 -tx1 /dev/urandom | tr -d ' \n')"
done > "${work}/lab.env"
chmod 600 "${work}/lab.env"

docker network create --internal "${name}" >/dev/null
# SYS_ADMIN: Samba keeps Windows permissions in extended attributes only root may write.
docker run -d --name "${name}" --hostname dc1 --network "${name}" --cap-add SYS_ADMIN --env-file "${work}/lab.env" wondarr-ad-lab >/dev/null
address="$(docker inspect "${name}" --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}')"

for ((second = 0; ; second++)); do
    # Samba answers DNS before its Kerberos (88), password (464) and LDAP (389) servers listen.
    if docker exec "${name}" bash -c '[[ -e /ready ]] && host -t SRV _ldap._tcp.dc._msdcs.lab.test 127.0.0.1 && for port in 88 389 464; do : < "/dev/tcp/127.0.0.1/${port}" || exit 1; done' >/dev/null 2>&1; then
        break
    fi
    if ((second > 90)); then
        docker logs --tail 40 "${name}" >&2
        echo "ad-lab: the domain did not start" >&2
        exit 1
    fi
    sleep 1
done

# The tests run in a plain container as well: Docker's own network is the only one that reaches the domain, and
# a machine without Kerberos packages is what Wondarr's image is.
docker run --rm --network "${name}" --dns "${address}" --add-host "fake.lab.test:${address}" --env-file "${work}/lab.env" \
    -e WONDARR_AD_LAB=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e HOME=/tmp -e DOTNET_ROOT=/dotnet \
    -e DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    -v "${DOTNET_ROOT:-$HOME/.dotnet}:/dotnet:ro" -v "${root}:${root}:ro" -w "${root}" \
    --tmpfs /tmp:exec ubuntu:26.04 \
    /dotnet/dotnet vstest "${tests}/bin/Debug/net10.0/Wondarr.ActiveDirectory.Tests.dll" \
    --TestCaseFilter:"${filter}" --logger:"console;verbosity=normal" --ResultsDirectory:/tmp
