#!/usr/bin/env bash
# Makes the domain LAB.TEST with the people and groups DomainLabTests expects, then runs it. Every password
# comes from scripts/ad-lab.sh, which makes new ones each time.
set -euo pipefail

samba-tool domain provision --realm=LAB.TEST --domain=LAB --server-role=dc --dns-backend=SAMBA_INTERNAL \
    --adminpass="${LAB_ADMINISTRATOR}" --option="posix:eadb=/var/lib/samba/private/eadb.tdb" >/dev/null 2>&1

samba-tool domain passwordsettings set --account-lockout-threshold=6 --reset-account-lockout-after=20 >/dev/null

for person in alice bob carol disabled mustchange expired nopreauth crowded planted victim joiner manager; do
    variable="LAB_${person^^}"
    samba-tool user add "${person}" "${!variable}" >/dev/null
done
samba-tool user disable disabled >/dev/null
samba-tool user setpassword mustchange --newpassword="${LAB_MUSTCHANGE}" --must-change-at-next-login >/dev/null

samba-tool group add "Wondarr Users" >/dev/null
samba-tool group add Family >/dev/null
samba-tool group add Newsletter --group-type=Distribution >/dev/null
samba-tool group addmembers "Wondarr Users" alice,Family >/dev/null
samba-tool group addmembers Family carol >/dev/null

# Changes an attribute the way an admin's tool would: no samba-tool command covers these.
change() {
    ldbmodify -H /var/lib/samba/private/sam.ldb >/dev/null
}

add_computer() {
    samba-tool computer add "$1" >/dev/null
    samba-tool user setpassword "$1\$" --newpassword="$2" >/dev/null
}

change <<'LDIF'
dn: CN=expired,CN=Users,DC=lab,DC=test
changetype: modify
replace: accountExpires
accountExpires: 130000000000000000
LDIF

change <<'LDIF'
dn: CN=nopreauth,CN=Users,DC=lab,DC=test
changetype: modify
replace: userAccountControl
userAccountControl: 4260352

dn: CN=planted,CN=Users,DC=lab,DC=test
changetype: modify
replace: description
description: Wondarr sign-in
-
add: servicePrincipalName
servicePrincipalName: HTTP/planted.lab.test
LDIF

# Two people who are no admins: one may only add computers, the other manages them.
computer=bf967a86-0de6-11d0-a285-00aa003049e2
allow() {
    local sid
    sid="$(samba-tool user show "$1" --attributes=objectSid | sed -n 's/^objectSid: //p')"
    samba-tool dsacl set --objectdn=CN=Computers,DC=lab,DC=test --sddl="${2//WHO/${sid}}" >/dev/null
}
allow joiner "(OA;CI;CC;${computer};;WHO)"
allow manager "(OA;CI;CCDC;${computer};;WHO)(OA;CIIO;RPWPCRCCDCLCLORCWOWDSDDTSW;;${computer};WHO)"

# Somebody in more groups than one answer holds.
python3 - > /tmp/crowd.ldif <<'PYTHON'
for number in range(300):
    print(f"dn: CN=crowd{number:03},CN=Users,DC=lab,DC=test\nchangetype: add\nobjectClass: group\n"
          f"sAMAccountName: crowd{number:03}\nmember: CN=crowded,CN=Users,DC=lab,DC=test\n")
PYTHON
ldbmodify -H /var/lib/samba/private/sam.ldb /tmp/crowd.ldif >/dev/null

# What the ready-made command leaves behind: AES, an address, and a password somebody has seen.
add_computer BYCOMMAND "${LAB_BYCOMMAND}"
change <<'LDIF'
dn: CN=BYCOMMAND,CN=Computers,DC=lab,DC=test
changetype: modify
replace: msDS-SupportedEncryptionTypes
msDS-SupportedEncryptionTypes: 24
-
add: servicePrincipalName
servicePrincipalName: HTTP/command.lab.test
LDIF
samba-tool user setpassword 'BYCOMMAND$' --newpassword="${LAB_BYCOMMAND}" >/dev/null

add_computer OLDCRYPTO "${LAB_OLDCRYPTO}"
change <<'LDIF'
dn: CN=OLDCRYPTO,CN=Computers,DC=lab,DC=test
changetype: modify
replace: msDS-SupportedEncryptionTypes
msDS-SupportedEncryptionTypes: 4
LDIF

add_computer TAKEN "${LAB_OLDCRYPTO}"
samba-tool spn add HTTP/taken.lab.test 'TAKEN$' >/dev/null

# A computer that says it is a directory. Its name leads to the domain controller, so that it answers at all.
add_computer FAKE "${LAB_OLDCRYPTO}"
samba-tool spn add ldap/fake.lab.test 'FAKE$' >/dev/null

# An account whose password is too new to be changed.
add_computer TOOYOUNG "${LAB_TOOYOUNG}"
change <<'LDIF'
dn: CN=TOOYOUNG,CN=Computers,DC=lab,DC=test
changetype: modify
replace: msDS-SupportedEncryptionTypes
msDS-SupportedEncryptionTypes: 24
LDIF
samba-tool user setpassword 'TOOYOUNG$' --newpassword="${LAB_TOOYOUNG}" >/dev/null
samba-tool domain passwordsettings set --min-pwd-age=2 >/dev/null

touch /ready
exec samba --foreground --no-process-group
