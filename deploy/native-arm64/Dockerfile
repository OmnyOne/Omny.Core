# What an ARM64 Linux host needs to compile for Lambda: a compiler and linker on the Lambda OS. The build mounts the
# host's .NET SDK, so the image holds none. AWS's build image is many times larger, and every CI run downloads it.
FROM public.ecr.aws/amazonlinux/amazonlinux:2023@sha256:0ed99536881b9e02ea8a14e10a8648e18eec4e4896c01adc87c40b45243ecdf3
LABEL org.opencontainers.image.source="https://github.com/OmnyOne/Omny.Core"
LABEL org.opencontainers.image.description=".NET Native AOT build tools for ARM64 Lambda"
# The .NET SDK needs ICU. Native AOT links with clang against zlib, and strips symbols with objcopy.
RUN dnf install -y --setopt=install_weak_deps=False clang binutils zlib-devel libicu && dnf clean all
