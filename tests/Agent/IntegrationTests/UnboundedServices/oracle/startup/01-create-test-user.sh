#!/bin/bash

# Copyright 2020 New Relic Corporation. All rights reserved.
# SPDX-License-Identifier: Apache-2.0

# Creates the integration test user in FREEPDB1, so that the tests do not log in as SYSTEM.
# Internet brute-force attempts lock SYS and SYSTEM; this user has a profile with no lockout.
# The image sources this file on each container start, so it must use return, not exit.

if [ -z "$ORACLE_TEST_USER" ] || [ -z "$ORACLE_TEST_PWD" ]; then
    echo "ORACLE_TEST_USER or ORACLE_TEST_PWD is not set; skipping test user setup."
    return 0
fi

if ! [[ "$ORACLE_TEST_USER" =~ ^[A-Za-z][A-Za-z0-9_]{0,29}$ ]] || [[ "${ORACLE_TEST_USER^^}" =~ ^(SYS|SYSTEM)$ ]]; then
    echo "ERROR: ORACLE_TEST_USER must be 1-30 letters, digits, or underscores, start with a letter, and not be SYS or SYSTEM."
    return 1
fi

if ! [[ "$ORACLE_TEST_PWD" =~ ^[A-Za-z0-9]{16,30}$ ]]; then
    echo "ERROR: ORACLE_TEST_PWD must be 16-30 letters or digits."
    return 1
fi

echo "Creating or updating test user ${ORACLE_TEST_USER^^} in FREEPDB1."
"$ORACLE_HOME"/bin/sqlplus -s "/ as sysdba" <<EOF
whenever sqlerror exit failure
alter session set container = FREEPDB1;
declare
    n number;
begin
    select count(*) into n from dba_profiles where profile = 'NR_TEST_PROFILE';
    if n = 0 then
        execute immediate 'create profile NR_TEST_PROFILE limit FAILED_LOGIN_ATTEMPTS UNLIMITED PASSWORD_LIFE_TIME UNLIMITED';
    end if;

    select count(*) into n from dba_users where username = upper('${ORACLE_TEST_USER}');
    if n = 0 then
        execute immediate 'create user ${ORACLE_TEST_USER} identified by "${ORACLE_TEST_PWD}" profile NR_TEST_PROFILE quota unlimited on SYSTEM';
    else
        execute immediate 'alter user ${ORACLE_TEST_USER} identified by "${ORACLE_TEST_PWD}" profile NR_TEST_PROFILE account unlock';
    end if;

    execute immediate 'grant create session, create table, create procedure to ${ORACLE_TEST_USER}';
end;
/
exit
EOF
