# DATABASE SCHEMA

## `SOAHeader`
```yaml
SOAHeader:
    Id: int (PK)
    DatabaseName: string
    CompanyName: string
    CompanyAddress: string
    BankAccountName: string
    BankAccountNumber: string
    BankAddress: string
    BankName: string
    DateIssued: datetime
    CreatedAt: datetime
    SoaType: string          # NearingDue | Overdue
    CardCode: string
    CustomerName: string
    CustomerAddress: string
    CustomerContactNo: string
    CustomerEmail: string
    TotalDue: decimal        # only due payables
    TotalBalance: decimal    # total balance including non-due payables
    Status: string           # Compiled | Rendered | Sent | CleanedUp | Failed
    RetryCount: int          # default 0
    LastError: string?
    RenderDate: datetime?
    SentDate: datetime?
    FailedDate: datetime?
    DeletedDate: datetime?
    indexes:
        - (Status, DatabaseName, Id)
        - (Status, Id)
        - UNIQUE (DatabaseName, CardCode) WHERE Status IN ('Compiled', 'Rendered')  # prevents duplicate in-flight SOAs while preserving history (Sent/CleanedUp/Failed) and allowing future SOAs once completed
```

## `SOAItem`
```yaml
SOAItem:
    Id: int (PK)
    OrderNo: string
    DeliveryDate: date       # DateOnly / DateTime
    DueDate: date            # DateOnly / DateTime
    Status: string
    TotalAmount: decimal
    Balance: decimal
    SOAHeaderId: int (FK -> SOAHeader.Id)
    indexes:
        - (SOAHeaderId)
```

## `BusinessPartnerIndex`
> NOTE: Do not store `daysSent` or `daysTracked` columns—they go stale daily. Compute elapsed days at runtime from `LastSent` and `LastTracked`.

```yaml
BusinessPartnerIndex:
    CardCode: string
    DatabaseName: string
    LastTracked: datetime    # set when SOA is compiled
    LastSent: datetime?      # nullable; set when SOA email is sent, cleared when recompiled
    indexes:
        - PRIMARY KEY (CardCode, DatabaseName)
```
