IF OBJECT_ID(N'[OrleansQuery]', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.OrleansQuery
    (
        QueryKey varchar(64) NOT NULL,
        QueryText varchar(8000) NOT NULL,
        CONSTRAINT OrleansQuery_Key PRIMARY KEY (QueryKey)
    );
END;
