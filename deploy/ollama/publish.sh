#!/usr/bin/env sh
# Builds the model image (deploy/ollama/Dockerfile) and pushes it to GHCR: deploy/ollama/publish.sh
#
# Run it after changing the Modelfile, from a machine signed in with `docker login ghcr.io` as someone who may
# write the repository's packages. The tag is the Modelfile's hash, which deploy/compose.release.yaml names
# (a unit test keeps the two in step), so commit the Modelfile and the new tag together.
#
#   IMAGE_REGISTRY  where to push (default ghcr.io/jschnepel)
set -eu

here=$(cd "$(dirname "$0")" && pwd)
registry=${IMAGE_REGISTRY:-ghcr.io/jschnepel}
tag=modelfile-$(sha256sum "$here/Modelfile" | cut -c1-12)
image="$registry/auction-ollama:$tag"

docker build -t "$image" "$here"
docker push "$image"
echo "Pushed $image"
echo "deploy/compose.release.yaml must name auction-ollama:$tag."
