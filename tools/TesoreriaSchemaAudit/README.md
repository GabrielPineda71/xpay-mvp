This is the shared database preservation kernel for the Treasury schema installer.
It has no entry point, connection settings, cloud context, credentials or payment
operation. It accepts an existing SQL connection and outer transaction supplied
by its caller. The application API does not compile or register it.

The SQL test project compiles this exact source by link and embeds its SQL
projection. A private installer may compile the same bytes, verify their source
digest and apply its own fixed migration and runtime authorization checks.

The integration test uses the isolated loopback QA database. It executes the
reviewed070–074 reentry inside one outer transaction, compares all previous row
and schema fingerprints, detects a synthetic Wallet discrepancy, rolls back and
checks that the original state is preserved. It does not certify a cloud
identity, a deployment package or permission to activate company spending.
