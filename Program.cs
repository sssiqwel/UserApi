using Microsoft.Data.SqlClient;
using UserApi.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<UpdateRequestLogger>();

var app = builder.Build();

var connectionString = app.Configuration.GetConnectionString("DefaultConnection")
                       ?? throw new InvalidOperationException("Строка подключения DefaultConnection не задана.");

EnsureSchema(connectionString);

app.MapGet("/api/users", () =>
{
    try
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id, Username, Email, Age FROM Users ORDER BY Id";
        using var reader = cmd.ExecuteReader();
        var list = new List<object>();
        while (reader.Read())
            list.Add(new
            {
                id = reader.GetInt32(0),
                username = reader.GetString(1),
                email = reader.GetString(2),
                age = reader.IsDBNull(3) ? (int?)null : reader.GetInt32(3)
            });
        return Results.Ok(list);
    }
    catch (SqlException ex)
    {
        return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

/// <summary>Задание 1 + 3 + 4 + 5: обновление Username, Email, Age в одной транзакции (несколько шагов).</summary>
app.MapPut("/api/users/{id:int}", async (int id, UserUpdateDto body, UpdateRequestLogger audit) =>
{
    const string operation = "PUT /api/users/{id}";
    try
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        await using (var updateCmd = connection.CreateCommand())
        {
            updateCmd.Transaction = transaction;
            updateCmd.CommandText = """
                                    UPDATE Users
                                    SET Username = @username, Email = @email, Age = @age
                                    WHERE Id = @id
                                    """;
            updateCmd.Parameters.AddWithValue("@id", id);
            updateCmd.Parameters.AddWithValue("@username", body.Username);
            updateCmd.Parameters.AddWithValue("@email", body.Email);
            updateCmd.Parameters.AddWithValue("@age", body.Age.HasValue ? body.Age.Value : DBNull.Value);

            var affected = await updateCmd.ExecuteNonQueryAsync();
            if (affected == 0)
            {
                await transaction.RollbackAsync();
                audit.Log(operation, success: false, $"user id={id} not found");
                return Results.NotFound(new { message = "Пользователь не найден." });
            }
        }

        await using (var auditCmd = connection.CreateCommand())
        {
            auditCmd.Transaction = transaction;
            auditCmd.CommandText = """
                                   INSERT INTO UserProfileAudit (UserId, ChangedAtUtc)
                                   VALUES (@userId, SYSUTCDATETIME())
                                   """;
            auditCmd.Parameters.AddWithValue("@userId", id);
            await auditCmd.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        audit.Log(operation, success: true, $"user id={id}");
        return Results.NoContent();
    }
    catch (SqlException ex)
    {
        audit.Log(operation, success: false, ex.Message);
        var status = ex.Number is -2 or 11 or 53 or 18456
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status500InternalServerError;
        return Results.Problem(
            title: "Ошибка при выполнении SQL-запроса",
            detail: ex.Message,
            statusCode: status);
    }
    catch (InvalidOperationException ex)
    {
        audit.Log(operation, success: false, ex.Message);
        return Results.Problem(
            title: "Ошибка подключения к базе данных",
            detail: ex.Message,
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (Exception ex)
    {
        audit.Log(operation, success: false, ex.Message);
        return Results.Problem(
            title: "Неожиданная ошибка при обновлении",
            detail: ex.Message,
            statusCode: StatusCodes.Status500InternalServerError);
    }
});

/// <summary>Задание 2 + 4 + 5: обновление Email только если Username совпадает (условие WHERE).</summary>
app.MapPut("/api/users/{id:int}/email", async (int id, ConditionalEmailDto body, UpdateRequestLogger audit) =>
{
    const string operation = "PUT /api/users/{id}/email";
    try
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
                          UPDATE Users
                          SET Email = @newEmail
                          WHERE Id = @id AND Username = @expectedUsername
                          """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@expectedUsername", body.ExpectedUsername);
        cmd.Parameters.AddWithValue("@newEmail", body.NewEmail);

        var affected = await cmd.ExecuteNonQueryAsync();
        if (affected == 0)
        {
            audit.Log(operation, success: false, $"no row for id={id} and username match");
            return Results.Json(
                new { message = "Обновление не выполнено: пользователь не найден или имя не совпадает." },
                statusCode: StatusCodes.Status409Conflict);
        }

        audit.Log(operation, success: true, $"user id={id}");
        return Results.NoContent();
    }
    catch (SqlException ex)
    {
        audit.Log(operation, success: false, ex.Message);
        var status = ex.Number is -2 or 11 or 53 or 18456
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status500InternalServerError;
        return Results.Problem(
            title: "Ошибка при выполнении SQL-запроса",
            detail: ex.Message,
            statusCode: status);
    }
    catch (InvalidOperationException ex)
    {
        audit.Log(operation, success: false, ex.Message);
        return Results.Problem(
            title: "Ошибка подключения к базе данных",
            detail: ex.Message,
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (Exception ex)
    {
        audit.Log(operation, success: false, ex.Message);
        return Results.Problem(
            title: "Неожиданная ошибка при обновлении",
            detail: ex.Message,
            statusCode: StatusCodes.Status500InternalServerError);
    }
});

app.MapGet("/", () => Results.Redirect("/api/users"));

app.Run();

static void EnsureSchema(string cs)
{
    var builder = new SqlConnectionStringBuilder(cs);
    var databaseName = builder.InitialCatalog;
    if (string.IsNullOrWhiteSpace(databaseName))
        throw new InvalidOperationException("В строке подключения не указана база данных (Initial Catalog).");

    builder.InitialCatalog = "master";
    using (var master = new SqlConnection(builder.ConnectionString))
    {
        master.Open();
        using var createDb = master.CreateCommand();
        var quotedName = databaseName.Replace("]", "]]");
        createDb.CommandText = $"""
                                IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE name = N'{databaseName.Replace("'", "''")}')
                                    CREATE DATABASE [{quotedName}];
                                """;
        createDb.ExecuteNonQuery();
    }

    using var connection = new SqlConnection(cs);
    connection.Open();
    using var cmd = connection.CreateCommand();
    cmd.CommandText = """
                        IF OBJECT_ID(N'dbo.Users', N'U') IS NULL
                        BEGIN
                            CREATE TABLE dbo.Users (
                                Id INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                Username NVARCHAR(100) NOT NULL,
                                Email NVARCHAR(255) NOT NULL,
                                Age INT NULL
                            );
                        END
                        ELSE IF NOT EXISTS (
                            SELECT 1 FROM sys.columns
                            WHERE object_id = OBJECT_ID(N'dbo.Users') AND name = N'Age')
                        BEGIN
                            ALTER TABLE dbo.Users ADD Age INT NULL;
                        END

                        IF OBJECT_ID(N'dbo.UserProfileAudit', N'U') IS NULL
                        BEGIN
                            CREATE TABLE dbo.UserProfileAudit (
                                Id INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                                UserId INT NOT NULL,
                                ChangedAtUtc DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                                CONSTRAINT FK_UserProfileAudit_Users FOREIGN KEY (UserId) REFERENCES dbo.Users (Id)
                            );
                        END

                        IF NOT EXISTS (SELECT 1 FROM dbo.Users)
                        BEGIN
                            INSERT INTO dbo.Users (Username, Email, Age)
                            VALUES (N'demo', N'demo@example.com', 21);
                        END
                        """;
    cmd.ExecuteNonQuery();
}

internal sealed record UserUpdateDto(string Username, string Email, int? Age);

internal sealed record ConditionalEmailDto(string ExpectedUsername, string NewEmail);
