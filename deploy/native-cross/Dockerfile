# The part of Microsoft's .NET cross-compile image that a Native AOT build uses: clang, lld, llvm-objcopy and the
# target's root file system. The full image is several times larger, and every CI run downloads it.
ARG SOURCE
ARG ROOTFS

FROM ${SOURCE} AS full
# The .NET SDK that the build mounts needs ICU. The LLVM tools need the C++ and compression libraries.
RUN mkdir -p /keep/usr/lib /keep/usr/local/bin /keep/usr/share \
    && cp -a /usr/lib/libicu* /usr/lib/libstdc++.so* /usr/lib/libgcc_s.so* /usr/lib/libz.so* /keep/usr/lib/ \
    && cp -a /usr/share/licenses /keep/usr/share/ \
    && cp -L /usr/local/bin/clang /keep/usr/local/bin/clang \
    && cp -L /usr/local/bin/lld /keep/usr/local/bin/lld \
    && cp -L /usr/local/bin/llvm-objcopy /keep/usr/local/bin/llvm-objcopy \
    && ln -s lld /keep/usr/local/bin/ld.lld

FROM mcr.microsoft.com/azurelinux/base/core:3.0
LABEL org.opencontainers.image.source="https://github.com/OmnyOne/Omny.Core"
LABEL org.opencontainers.image.description="Trimmed .NET Native AOT cross-compile image"
COPY --from=full /keep/ /
COPY --from=full /usr/local/lib/clang /usr/local/lib/clang
COPY --from=full /crossrootfs/${ROOTFS} /crossrootfs/${ROOTFS}
ADD --chmod=644 https://raw.githubusercontent.com/llvm/llvm-project/llvmorg-20.1.8/LICENSE.TXT /usr/local/share/llvm/LICENSE.TXT
