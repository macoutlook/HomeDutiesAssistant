#!/usr/bin/env bash
# Deploy a CI-built web image to this VPS. Invoked by GitHub Actions through a
# forced SSH command (authorized_keys: command="/opt/HomeDutiesAssistant/deploy/deploy.sh",restrict),
# so the image tag arrives in SSH_ORIGINAL_COMMAND. Manual use / rollback:
#   /opt/HomeDutiesAssistant/deploy/deploy.sh <40-char commit sha>
#
# Never recreates volumes. If db/init changed, it stops: schema changes need a
# manual `docker compose down -v` + restore.
#
# The whole body is inside main() so bash parses it fully before `git checkout`
# can replace this file mid-run.
set -euo pipefail

main() {
  local tag="${SSH_ORIGINAL_COMMAND:-${1:-}}"
  if [[ ! "$tag" =~ ^[0-9a-f]{40}$ ]]; then
    echo "usage: deploy.sh <40-char commit sha>" >&2
    exit 2
  fi

  cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/.."

  local old
  old=$(git rev-parse HEAD)
  git fetch --quiet origin main
  # Deploy exactly the commit CI built (also works for rollback to an older sha).
  if ! git merge-base --is-ancestor "$tag" origin/main; then
    echo "commit $tag is not on origin/main, refusing" >&2
    exit 2
  fi

  if ! git diff --quiet "$old" "$tag" -- db/init; then
    echo "db/init differs between $old and $tag: schema change needs a manual migration, not deploying" >&2
    exit 1
  fi

  git checkout --quiet --detach "$tag"

  local backup_dir="${BACKUP_DIR:-/backup}"
  mkdir -p "$backup_dir"
  local dump
  dump="$backup_dir/pre-$(date +%F-%H%M%S)-${tag:0:7}.sql.gz"
  docker compose exec -T pgvector pg_dump -U home homeduties | gzip > "$dump"
  echo "backup: $dump"

  export WEB_TAG="$tag"
  docker compose pull web
  docker compose up -d --no-build

  local site
  site=$(grep -E '^SITE_ADDRESS=' .env | cut -d= -f2- | tr -d '"' | awk '{print $1}')
  local ok=0
  for _ in $(seq 1 12); do
    if curl -fsS -o /dev/null "https://${site}/login"; then ok=1; break; fi
    sleep 5
  done
  if [[ "$ok" -ne 1 ]]; then
    echo "healthcheck failed: https://${site}/login; previous deploy: $(cat .deployed-tag 2>/dev/null || echo unknown)" >&2
    exit 1
  fi

  echo "$tag" > .deployed-tag
  docker image prune -f >/dev/null
  echo "deployed $tag"
}

main "$@"
