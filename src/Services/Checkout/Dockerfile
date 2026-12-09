FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /repo
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/ src/
RUN dotnet publish src/Services/Checkout/Lab.Orders.Host -c Release -o /out/orders --nologo
RUN dotnet publish src/Services/Checkout/Lab.Inventory.Host -c Release -o /out/inventory --nologo
RUN dotnet publish src/Services/Checkout/Lab.Payments.Host -c Release -o /out/payments --nologo
RUN dotnet publish src/Services/Checkout/Lab.Invoices.Host -c Release -o /out/invoices --nologo
RUN dotnet publish src/Services/Checkout/Lab.Notifications.Host -c Release -o /out/notifications --nologo
RUN dotnet publish src/Services/Checkout/Lab.Antifraud.Host -c Release -o /out/antifraud --nologo

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app
USER app
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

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
