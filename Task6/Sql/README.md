# Clinic Database Scripts

Run these scripts from Command Prompt against the local default SQL Server instance.

Create and seed the database:

```bat
"C:\Program Files\Microsoft SQL Server\Client SDK\ODBC\180\Tools\Binn\SQLCMD.EXE" -S DESKTOP-787O692 -No -E -i "C:\Users\Anton\RiderProjects\Task6\Task6\Sql\01_create_and_seed_clinic.sql"
```

Drop only the tables:

```bat
"C:\Program Files\Microsoft SQL Server\Client SDK\ODBC\180\Tools\Binn\SQLCMD.EXE" -S DESKTOP-787O692 -No -E -i "C:\Users\Anton\RiderProjects\Task6\Task6\Sql\02_drop_clinic_tables.sql"
```

Drop the whole database:

```bat
"C:\Program Files\Microsoft SQL Server\Client SDK\ODBC\180\Tools\Binn\SQLCMD.EXE" -S DESKTOP-787O692 -No -E -i "C:\Users\Anton\RiderProjects\Task6\Task6\Sql\03_drop_clinic_database.sql"
```

After running the seed script, restart the API and open:

```text
http://localhost:5000/api/appointments
```
