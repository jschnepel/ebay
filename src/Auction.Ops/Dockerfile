# The operator console and the MCP server it starts, in one image (ADR-0006). Build context: the repository root
# (see deploy/compose.yaml). Images pinned by digest, the same as the simulator's.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:fe0fd4e93bd2fbb47c883b7a6369e5c8d3db8bf01cdc5981f6ee35fbdf3ff4fb AS build
WORKDIR /repo
COPY .editorconfig global.json Directory.Build.props Directory.Packages.props ./
COPY eng/ eng/
COPY src/Auction.Mcp/Auction.Mcp.csproj src/Auction.Mcp/packages.lock.json src/Auction.Mcp/
COPY src/Auction.Ops/Auction.Ops.csproj src/Auction.Ops/packages.lock.json src/Auction.Ops/
RUN dotnet restore --locked-mode src/Auction.Mcp/Auction.Mcp.csproj \
    && dotnet restore --locked-mode src/Auction.Ops/Auction.Ops.csproj
COPY src/Auction.Mcp/ src/Auction.Mcp/
COPY src/Auction.Ops/ src/Auction.Ops/
RUN dotnet publish src/Auction.Mcp/Auction.Mcp.csproj --no-restore -c Release -o /app \
    && dotnet publish src/Auction.Ops/Auction.Ops.csproj --no-restore -c Release -o /app

# The same chiseled runtime as the other services: no shell or package manager, a non-root user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled@sha256:7c625e44e5d588b4d7b2a913e94ca4bd5098ce47442da404829e4c7936a764e1
WORKDIR /app
COPY --from=build /app ./
ENV MCP_COMMAND=dotnet MCP_ARGS=/app/Auction.Mcp.dll
ENTRYPOINT ["dotnet", "Auction.Ops.dll"]
