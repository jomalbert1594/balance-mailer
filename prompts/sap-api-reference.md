# SAP API REFERENCE

## Session Management & Pagination
- **Login**:
  - `POST /b1s/v1/Login` (and `POST /b1s/v2/Login` if using a separate `HttpClient` for v2).
  - Request body:
    ```yaml
    LoginRequest:
        CompanyDB: string
        Username: string
        Password: string
    ```
  - NOTE: If your target SAP B1 Service Layer version exposes all required entities on `/b1s/v2/`, you can unify all calls on v2 and avoid dual sessions/clients.
- **Logout & Session Refresh**:
  - Call `POST /b1s/v1/Logout` (and v2 `/Logout` if used) after finishing each database run.
  - Handle `401 Unauthorized` mid-run on long batches by re-logging in and retrying the failed request once.
- **Batching / Pagination**:
  - Pass header `Prefer: odata.maxpagesize=<batchSize>` on collection queries and follow `@odata.nextLink` until no further pages remain.

## Endpoints

- **Fetching current company details**:
  - `POST /b1s/v2/CompanyService_GetAdminInfo`
  - Create a separate `HttpClient` for v2 if sessions for v1 and v2 are separate, and store the result in a local variable for the database run.
  - Sample query (verify `$select` support on your target SL version): `?$select=CompanyName,Address,PhoneNumber1,PhoneNumber2`
  - Useful fields: `CompanyName`, `Address`, `PhoneNumber1`, `PhoneNumber2`

- **Fetching Business Partners with existing balance (termed customers only)**:
  - `GET /b1s/v1/BusinessPartners`
  - Sample filter and select: `?$filter=CurrentAccountBalance gt 0 and CardType eq 'cCustomer'&$select=CardCode,CardName,CurrentAccountBalance,EmailAddress,Address,Phone1,Cellular,CardType,PayTermsGrpCode`
  - Useful fields: `CardCode`, `CardName`, `CurrentAccountBalance`, `EmailAddress`, `Address`, `Phone1`, `Cellular`, `CardType`, `PayTermsGrpCode`
  - Filter to `CardType eq 'cCustomer'` and exclude non-termed (Cash/COD) `PayTermsGrpCode` values as configured for your SAP setup.

- **Fetching Invoices with open status**:
  - `GET /b1s/v1/Invoices`
  - Sample filter and select: `?$filter=DocumentStatus eq 'bost_Open' and CardCode eq '<CardCode>'&$select=DocEntry,DocNum,CardCode,DocDate,DocDueDate,DocumentStatus,DocTotal,PaidToDate`
  - Useful fields: `DocEntry`, `DocNum`, `CardCode`, `DocDate`, `DocDueDate`, `DocumentStatus`, `DocTotal`, `PaidToDate`
  - Mapping notes:
    - `OrderNo` ← `DocNum`
    - `DeliveryDate` ← `DocDate` (or linked Delivery document date if required)
    - `Balance` ← `DocTotal - PaidToDate`

- **Fetching bank branch details**:
  - `GET /b1s/v1/HouseBankAccounts`
  - Sample filter and select: `?$select=AccNo,Branch,AccountName,BankCode&$filter=AccNo eq '<BankAccountNo>'`
  - `BankAccountNo` comes from `DatabaseOptions.<DatabaseName>.BankAccountNo` in `appsettings.json`.
  - Useful fields: `AccNo`, `Branch`, `AccountName`, `BankCode`
  - `Branch` is the branch address.

- **Fetching the bank**:
  - `GET /b1s/v1/Banks`
  - Sample filter and select: `?$select=BankCode,BankName&$filter=BankCode eq '<BankCode from HouseBankAccounts>'`
  - Useful fields: `BankCode`, `BankName`
