#!/bin/bash

# Copyright 2020 New Relic Corporation. All rights reserved.
# SPDX-License-Identifier: Apache-2.0

# Script to extract database credentials from JSON configuration and create Kubernetes secret

set -e

# Function to check if a variable is empty or null
check_variable() {
    if [ -z "$1" ] || [ "$1" == "null" ]; then
        echo "Error: $2 is empty or null. Check your TEST_SECRETS JSON."
        exit 1
    fi
}

# Check if TEST_SECRETS environment variable exists
if [ -z "$TEST_SECRETS" ]; then
    echo "Error: TEST_SECRETS environment variable is not set"
    exit 1
fi

# Extract values from JSON in TEST_SECRETS
echo "$TEST_SECRETS" > test_secrets.json

# Extract database credentials from the JSON file
MONGO_USER=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.MongoDBTests.CustomSettings.ConnectionString' test_secrets.json | sed -E 's/mongodb:\/\/([^:]+):.+/\1/')
check_variable "$MONGO_USER" "MONGO_USER"
MONGO_PASSWORD=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.MongoDBTests.CustomSettings.ConnectionString' test_secrets.json | sed -E 's/mongodb:\/\/[^:]+:([^@]+)@.+/\1/')
check_variable "$MONGO_PASSWORD" "MONGO_PASSWORD"

POSTGRES_USER=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.PostgresTests.CustomSettings.ConnectionString' test_secrets.json | grep -o 'User Id=[^;]*' | sed 's/User Id=//')
check_variable "$POSTGRES_USER" "POSTGRES_USER"
POSTGRES_PASSWORD=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.PostgresTests.CustomSettings.ConnectionString' test_secrets.json | grep -o 'Password=[^;]*' | sed 's/Password=//')
check_variable "$POSTGRES_PASSWORD" "POSTGRES_PASSWORD"

MSSQL_SA_PASSWORD=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.MSSQLTests.CustomSettings.ConnectionString' test_secrets.json | grep -o 'Password=[^;]*' | sed 's/Password=//')
check_variable "$MSSQL_SA_PASSWORD" "MSSQL_SA_PASSWORD"

MYSQL_ROOT_PASSWORD=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.MySQLTests.CustomSettings.ConnectionString' test_secrets.json | grep -o 'Password=[^;]*' | sed 's/Password=//')
check_variable "$MYSQL_ROOT_PASSWORD" "MYSQL_ROOT_PASSWORD"

COUCHBASE_ADMINISTRATOR_PASSWORD=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.CouchbaseTests.CustomSettings.Password' test_secrets.json)
check_variable "$COUCHBASE_ADMINISTRATOR_PASSWORD" "COUCHBASE_ADMINISTRATOR_PASSWORD"

REDIS_PASSWORD=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.StackExchangeRedisTests.CustomSettings.Password' test_secrets.json)
check_variable "$REDIS_PASSWORD" "REDIS_PASSWORD"

RABBITMQ_DEFAULT_USER=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.RabbitMqTests.CustomSettings.Username' test_secrets.json)
check_variable "$RABBITMQ_DEFAULT_USER" "RABBITMQ_DEFAULT_USER"
RABBITMQ_DEFAULT_PASS=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.RabbitMqTests.CustomSettings.Password' test_secrets.json)
check_variable "$RABBITMQ_DEFAULT_PASS" "RABBITMQ_DEFAULT_PASS"
IBMMQ_APP_PASSWORD=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.IbmMqTests.CustomSettings.Password' test_secrets.json)
check_variable "$IBMMQ_APP_PASSWORD" "IBMMQ_APP_PASSWORD"
IBMMQ_ADMIN_PASSWORD=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.IbmMqTests.CustomSettings.AdminPassword' test_secrets.json)
check_variable "$IBMMQ_ADMIN_PASSWORD" "IBMMQ_ADMIN_PASSWORD"
IBMMQ_COLLECTOR_LICENSE_KEY=$(jq -r '.IntegrationTestConfiguration.DefaultSetting.LicenseKey' test_secrets.json)
check_variable "$IBMMQ_COLLECTOR_LICENSE_KEY" "IBMMQ_COLLECTOR_LICENSE_KEY"

ELASTIC_PASSWORD=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.ElasticSearch9Tests.CustomSettings.Password' test_secrets.json)
check_variable "$ELASTIC_PASSWORD" "ELASTIC_PASSWORD"

ORACLE_TEST_USER=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.OracleTests.CustomSettings.ConnectionString' test_secrets.json | grep -o 'User Id=[^;]*' | sed 's/User Id=//')
check_variable "$ORACLE_TEST_USER" "ORACLE_TEST_USER"
ORACLE_TEST_PWD=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.OracleTests.CustomSettings.ConnectionString' test_secrets.json | grep -o 'Password=[^;]*' | sed 's/Password=//')
check_variable "$ORACLE_TEST_PWD" "ORACLE_TEST_PWD"
# Same rules as oracle/startup/01-create-test-user.sh, so a bad value fails here and not silently in the pod
if ! [[ "$ORACLE_TEST_USER" =~ ^[A-Za-z][A-Za-z0-9_]{0,29}$ ]] || [[ "${ORACLE_TEST_USER^^}" =~ ^(SYS|SYSTEM)$ ]]; then
    echo "Error: the OracleTests user must be a dedicated test user (1-30 letters, digits, or underscores, starting with a letter), not SYS or SYSTEM."
    exit 1
fi
if ! [[ "$ORACLE_TEST_PWD" =~ ^[A-Za-z0-9]{16,30}$ ]]; then
    echo "Error: the OracleTests password must be 16-30 letters or digits."
    exit 1
fi

# The public Oracle port stays out of the repo; deploy_to_aks.sh substitutes it into k8s/oracle.yaml
ORACLE_PORT=$(jq -r '.IntegrationTestConfiguration.TestSettingOverrides.OracleTests.CustomSettings.ConnectionString' test_secrets.json | grep -o 'Data Source=[^;]*' | sed -E 's/Data Source=[^:]*:([0-9]+).*/\1/')
if ! [[ "$ORACLE_PORT" =~ ^[1-9][0-9]{3,4}$ ]] || [ "$ORACLE_PORT" -lt 1024 ] || [ "$ORACLE_PORT" -gt 65535 ] || [ "$ORACLE_PORT" -eq 1521 ]; then
    echo "Error: the OracleTests Data Source must be host:port/service with a port from 1024 to 65535, not 1521."
    exit 1
fi
if [ -n "$GITHUB_ENV" ]; then
    echo "::add-mask::$ORACLE_PORT"
    echo "ORACLE_PORT=$ORACLE_PORT" >> "$GITHUB_ENV"
fi

# Nothing logs in as SYS or SYSTEM remotely; use kubectl exec and "sqlplus / as sysdba" for admin work
ORACLE_PWD=$(openssl rand -hex 16)


# Echo values of extracted credentials (unredacted for testing purposes)
# uncomment for local testing
# echo "--- Extracted Credentials (TESTING - SHOWING ALL VALUES) ---"
# echo "MongoDB User: $MONGO_USER"
# echo "MongoDB Password: $MONGO_PASSWORD"
# echo "Postgres User: $POSTGRES_USER"
# echo "Postgres Password: $POSTGRES_PASSWORD"
# echo "MSSQL SA Password: $MSSQL_SA_PASSWORD"
# echo "MySQL Root Password: $MYSQL_ROOT_PASSWORD"
# echo "Couchbase Admin Password: $COUCHBASE_ADMINISTRATOR_PASSWORD"
# echo "Redis Password: $REDIS_PASSWORD"
# echo "RabbitMQ User: $RABBITMQ_DEFAULT_USER"
# echo "RabbitMQ Password: $RABBITMQ_DEFAULT_PASS"
# echo "Elastic Password: $ELASTIC_PASSWORD"
# echo "Oracle Test User: $ORACLE_TEST_USER"
# echo "Oracle Test Password: $ORACLE_TEST_PWD"
# echo "-------------------------------------------------------"

# Remove the temporary file for security
rm test_secrets.json

# Create the Kubernetes Secret manifest
cat <<EOF > k8s/unboundedservices-secrets.yaml
# Shared Kubernetes Secret for all service credentials
apiVersion: v1
kind: Secret
metadata:
  name: unboundedservices-secrets
  namespace: unbounded-services
type: Opaque
data:
  MONGO_INITDB_ROOT_USERNAME: $(echo -n "$MONGO_USER" | base64)
  MONGO_INITDB_ROOT_PASSWORD: $(echo -n "$MONGO_PASSWORD" | base64)
  POSTGRES_USER: $(echo -n "$POSTGRES_USER" | base64)
  POSTGRES_PASSWORD: $(echo -n "$POSTGRES_PASSWORD" | base64)
  MSSQL_SA_PASSWORD: $(echo -n "$MSSQL_SA_PASSWORD" | base64)
  MYSQL_ROOT_PASSWORD: $(echo -n "$MYSQL_ROOT_PASSWORD" | base64)
  COUCHBASE_ADMINISTRATOR_PASSWORD: $(echo -n "$COUCHBASE_ADMINISTRATOR_PASSWORD" | base64)
  REDIS_PASSWORD: $(echo -n "$REDIS_PASSWORD" | base64)
  RABBITMQ_DEFAULT_USER: $(echo -n "$RABBITMQ_DEFAULT_USER" | base64)
  RABBITMQ_DEFAULT_PASS: $(echo -n "$RABBITMQ_DEFAULT_PASS" | base64)
  IBMMQ_APP_PASSWORD: $(echo -n "$IBMMQ_APP_PASSWORD" | base64)
  IBMMQ_ADMIN_PASSWORD: $(echo -n "$IBMMQ_ADMIN_PASSWORD" | base64)
  IBMMQ_COLLECTOR_LICENSE_KEY: $(echo -n "$IBMMQ_COLLECTOR_LICENSE_KEY" | base64)
  ELASTIC_PASSWORD: $(echo -n "$ELASTIC_PASSWORD" | base64)
  ORACLE_PWD: $(echo -n "$ORACLE_PWD" | base64)
  ORACLE_TEST_USER: $(echo -n "$ORACLE_TEST_USER" | base64)
  ORACLE_TEST_PWD: $(echo -n "$ORACLE_TEST_PWD" | base64)
EOF

echo "Kubernetes Secret manifest created successfully at k8s/unboundedservices-secrets.yaml"
