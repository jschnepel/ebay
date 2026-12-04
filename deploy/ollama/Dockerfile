# The ops console's model as an image (ADR-0006): Ollama with auction-operator already built inside, so a host
# pulls it from GHCR like the other images instead of downloading the base model itself. Built and pushed by
# deploy/ollama/publish.sh; the release names it by the Modelfile's hash.
FROM ollama/ollama:0.40.19@sha256:7e8c7ba387b11b09dcce1eff1118b1ab433564ed263434a7730c209f2ee346f4

LABEL org.opencontainers.image.source=https://github.com/jschnepel/ebay
LABEL org.opencontainers.image.description="Ollama with the auction-operator model for the operator console"

# Outside /root/.ollama, so a volume mounted there can't hide the built model.
ENV OLLAMA_MODELS=/models

COPY Modelfile init.sh /modelfile/

# Starts the server for the build alone, waits for it (at most 60 s), then pulls, checks and creates the model.
RUN ollama serve & server=$!; \
    for attempt in $(seq 60); do ollama list >/dev/null 2>&1 && break; sleep 1; done; \
    sh /modelfile/init.sh; \
    kill "$server"
