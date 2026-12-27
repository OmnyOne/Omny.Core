#!/bin/sh
set -eu
cd "${LAMBDA_TASK_ROOT:-.}"
exec ./Omny.Sample.ApiHost
