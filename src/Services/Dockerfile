# Every service image, built from one compile. The build stage restores and builds all hosts listed in Services.slnf in a single
# parallel MSBuild run, so the shared building blocks compile once, then publishes each host without building again. Each image is a
# target that copies only its own output onto the ASP.NET runtime. Build one with --target <name>; compose and bake share the build stage.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /repo
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig EventSourcingLab.sln ./
COPY src/ src/
RUN dotnet build src/Services/Services.slnf -c Release --nologo
RUN set -e; \
    for host in \
      Accounts/Lab.Accounts.Api:accounts \
      AgentTools/Lab.AgentTools.Api:agenttools \
      AlertSink/Lab.AlertSink.Api:alertsink \
      Bff/Lab.Bff.Host:bff \
      Checkout/Lab.Orders.Host:orders \
      Checkout/Lab.Inventory.Host:inventory \
      Checkout/Lab.Payments.Host:payments \
      Checkout/Lab.Invoices.Host:invoices \
      Checkout/Lab.Notifications.Host:notifications \
      Checkout/Lab.Antifraud.Host:antifraud \
      FakeBank/Lab.FakeBank.Api:fakebank \
      FakeServiceBus/Lab.FakeServiceBus.Api:fakeservicebus \
      Gateway/Lab.Gateway:gateway \
      Identity/Lab.Identity.Host:identity \
      Ledger/Lab.Ledger.Api:ledger \
      Transfers/Lab.Transfers.Host:transfers; \
    do dotnet publish "src/Services/${host%%:*}" -c Release --no-build -o "/out/${host##*:}" --nologo; done

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
USER app
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

FROM runtime AS accounts
COPY --from=build /out/accounts .
ENTRYPOINT ["dotnet", "Lab.Accounts.Api.dll"]

FROM runtime AS agenttools
USER root
RUN mkdir -p /data && chown app:app /data
USER app
COPY --from=build /out/agenttools .
ENTRYPOINT ["dotnet", "Lab.AgentTools.Api.dll"]

FROM runtime AS alertsink
COPY --from=build /out/alertsink .
ENTRYPOINT ["dotnet", "Lab.AlertSink.Api.dll"]

FROM runtime AS bff
COPY --from=build /out/bff .
ENTRYPOINT ["dotnet", "Lab.Bff.Host.dll"]

FROM runtime AS orders
COPY --from=build /out/orders .
ENTRYPOINT ["dotnet", "Lab.Orders.Host.dll"]

FROM runtime AS inventory
COPY --from=build /out/inventory .
ENTRYPOINT ["dotnet", "Lab.Inventory.Host.dll"]

FROM runtime AS payments
COPY --from=build /out/payments .
ENTRYPOINT ["dotnet", "Lab.Payments.Host.dll"]

FROM runtime AS invoices
COPY --from=build /out/invoices .
ENTRYPOINT ["dotnet", "Lab.Invoices.Host.dll"]

FROM runtime AS notifications
COPY --from=build /out/notifications .
ENTRYPOINT ["dotnet", "Lab.Notifications.Host.dll"]

FROM runtime AS antifraud
COPY --from=build /out/antifraud .
ENTRYPOINT ["dotnet", "Lab.Antifraud.Host.dll"]

FROM runtime AS fakebank
COPY --from=build /out/fakebank .
ENTRYPOINT ["dotnet", "Lab.FakeBank.Api.dll"]

FROM runtime AS fakeservicebus
COPY --from=build /out/fakeservicebus .
ENTRYPOINT ["dotnet", "Lab.FakeServiceBus.Api.dll"]

FROM runtime AS gateway
COPY --from=build /out/gateway .
ENTRYPOINT ["dotnet", "Lab.Gateway.dll"]

FROM runtime AS identity
COPY --from=build /out/identity .
ENTRYPOINT ["dotnet", "Lab.Identity.Host.dll"]

FROM runtime AS ledger
COPY --from=build /out/ledger .
ENTRYPOINT ["dotnet", "Lab.Ledger.Api.dll"]

FROM runtime AS transfers
COPY --from=build /out/transfers .
ENTRYPOINT ["dotnet", "Lab.Transfers.Host.dll"]
