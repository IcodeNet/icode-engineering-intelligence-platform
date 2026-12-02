#!/usr/bin/env bash
# Sourced by the scripts that call `gh` (fetch-review-host.sh, resolve-release.sh). It points `gh` at the server that runs the
# job, so the EIP repository (eip-repository) is read from that server and not from github.com.
#
# GitHub Actions sets GITHUB_SERVER_URL on every runner (https://github.com on GitHub.com) but does not set GH_HOST. `gh` talks to
# github.com unless GH_HOST names another host, so on GitHub Enterprise Server every `gh release download` and `gh api` call would
# otherwise leave the instance. When GH_HOST is unset and GITHUB_SERVER_URL names a host other than github.com, this exports GH_HOST
# for that host and, because `gh` reads the token for an enterprise host from GH_ENTERPRISE_TOKEN, copies GH_TOKEN to it when that is
# unset. A GH_HOST that the caller sets is kept as it is.
#
# This is exercised with a stub `gh` only; no run against a real GitHub Enterprise Server is part of CI (docs/wiki/GitHub-Enterprise-Server.md).
#
# Sets EIP_GH_HOST_NON_DEFAULT=true when `gh` is pointed at a host other than github.com, so that a caller can say so in an error.
EIP_GH_HOST_NON_DEFAULT=false
eip_gh_host_setup() {
  local url="${GITHUB_SERVER_URL:-}" host=""
  if [[ -n "${GH_HOST:-}" ]]; then
    [[ "${GH_HOST}" != "github.com" ]] && EIP_GH_HOST_NON_DEFAULT=true
    return 0
  fi
  [[ -n "${url}" ]] || return 0
  if [[ ! "${url}" =~ ^https?://([A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?)(:[0-9]{1,5})?/?$ ]]; then
    echo "::error::GITHUB_SERVER_URL is not a plain http(s) server address, so the GitHub CLI cannot be pointed at it"
    return 1
  fi
  host="${BASH_REMATCH[1]}"
  [[ "${host}" != "github.com" ]] || return 0
  export GH_HOST="${host}"
  EIP_GH_HOST_NON_DEFAULT=true
  if [[ -z "${GH_ENTERPRISE_TOKEN:-}" && -n "${GH_TOKEN:-}" ]]; then
    export GH_ENTERPRISE_TOKEN="${GH_TOKEN}"
  fi
  echo "GitHub server is ${host}: the GitHub CLI is pointed at it (GH_HOST)."
}
