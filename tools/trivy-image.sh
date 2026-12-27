#!/usr/bin/env bash
#
# Prints the Trivy image the tools here run, a tag and the digest it had when it was checked:
#
#   tools/trivy-image.sh    # aquasec/trivy:<version>@sha256:...
#
# One place, so the daily scan and a release's SBOMs never run different ones.
#
# TRIVY IS PINNED BY DIGEST. Its release channel was hijacked in March 2026 - a malicious v0.69.4
# binary and image, and v0.69.5 and v0.69.6 on Docker Hub - so it runs from a tag and digest checked
# against its own release, never a floating tag or its GitHub Action. Whoever runs it hands it nothing
# but a saved image: never the registry's login.
set -euo pipefail

# Checked against https://github.com/aquasecurity/trivy/releases/tag/v0.74.0 (2026-08-14), after the
# versions GHSA-69fq-xp46-6x23 lists as compromised. Move tag and digest together.
printf '%s\n' "aquasec/trivy:0.74.0@sha256:62b1e65e8869bc4b4c6aa4fa2b21595256c7c2f6018a9d9ad61caf87187c1969"
