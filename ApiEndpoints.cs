using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Server.HttpSys;
using Microsoft.EntityFrameworkCore;
using TOIR_API.Data;
using TOIR_API.Models;
using TOIR_API.Services;
using BC = BCrypt.Net.BCrypt;

namespace TOIR_API;

public static class ApiEndpoints
{
    public static void MapAll(WebApplication app)
    {
        MapAuth(app);
        MapDashBoard(app);
        MapEquipment(app);
        MapTypesTO(app);
        MapSchedule(app);
        MapWO(app);
        MapUser(app);
        MapBrigades(app);
        MapMatherials(app);
    }


    static void MapAuth(WebApplication app)
    {
        var g = app.MapGroup("/auth").WithTags("Auth").RequireAuthorization();

        g.MapPost("/login", async (LoginRequest req, AppDbContext db, JwtService jwt) =>
        {
            var err = ValidationService.Check(ValidationService.Validate(req));
            if (err is not null) return err;

            var user = await db.Users.FirstOrDefaultAsync(u => u.Email == req.Email);

            if (user is null || !BC.Verify(req.Password, user.PasswordHash)){
                return Api.Fail("Неверный Email или пароль", 401, "INVALID_CREDENTIALS");
            }

            var oldTokens = await db.RefreshTokens
                .Where(t => t.UserId == user.Id && t.IsRevoked != true)
                .ToListAsync();
            oldTokens.ForEach(t => t.IsRevoked = true);

            var refresh = await CreateRefreshToken(user.Id, db);
            return Api.Ok(new AuthResponce(
                jwt.Generate(user), refresh.Token, user.Role
            ));

        }).AllowAnonymous();

        g.MapPost("/register", async (RegisterRequest req, AppDbContext db, JwtService jwt) =>
        {
            var err = ValidationService.Check(ValidationService.Validate(req));
            if (err is not null) return err;

            var user = await db.Users
                .FirstOrDefaultAsync(u => u.Email == req.Email);

            if (user is not null)
                return Api.Fail("Данный Email уже зарегестрирован", 401, "INVALID_CREDENTIALS");

            var newUser = new User()
            {
                Email = req.Email,
                PasswordHash = BC.HashPassword(req.Password),
                FirstName = req.FirstName,
                LastName = req.LastName,
                Patronymic = req.MiddleName,
                Phone = req.Phone,
                Role = "master"
            };

            await db.Users.AddAsync(newUser);
            await db.SaveChangesAsync();
            var refresh = await CreateRefreshToken(newUser.Id, db);
            return Api.Ok(new AuthResponce(
                jwt.Generate(newUser), refresh.Token, newUser.Role
            ));
        }).AllowAnonymous();

        g.MapPost("/logout", async (RefreshRequest req, AppDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(req.RefreshToken))
                return Api.BadRequest("RefreshToken обязателен");

            var token = await db.RefreshTokens
                .FirstOrDefaultAsync(t => t.Token == req.RefreshToken && t.IsRevoked != true);

            if (token is not null)
            {
                token.IsRevoked = true;
                await db.SaveChangesAsync();
            }
            return Api.Ok<object?>(null, "Выход выполнен");
        });

        g.MapPost("/refresh", async (RefreshRequest req, AppDbContext db, JwtService jwt) =>
        {
            if (string.IsNullOrWhiteSpace(req.RefreshToken))
                return Api.BadRequest("RefreshToken обязателен");

            var token = await db.RefreshTokens
                .Include(t => t.User)
                .FirstOrDefaultAsync(t => t.Token == req.RefreshToken);

            if (token is null || token.IsRevoked == true || token.ExpiresAt < DateTimeOffset.UtcNow)
            {
                return Api.Fail("Токен недействителен или истёк", 401, "INVALID_REFRESH_TOKEN");
            }

            token.IsRevoked = true;
            var newRefresh = await CreateRefreshToken(token.UserId!.Value, db);

            return Api.Ok(new AuthResponce(
                jwt.Generate(token.User),
                newRefresh.Token,
                token.User.Role
            ));
        });
    }

    static async Task<RefreshToken> CreateRefreshToken(int userId, AppDbContext db)
    {
        var token = new RefreshToken
        {
            UserId = userId,
            Token = Convert.ToBase64String(Guid.NewGuid().ToByteArray()) +
                    Convert.ToBase64String(Guid.NewGuid().ToByteArray()),
            ExpiresAt = DateTime.UtcNow.AddDays(30),
        };
        db.RefreshTokens.Add(token);
        await db.SaveChangesAsync();
        return token;
    }

    static void MapUser(WebApplication app)
    {
        var g = app.MapGroup("/users").WithTags("Users").RequireAuthorization();

        g.MapGet("/me", async (JwtService jwt, AppDbContext db, HttpContext ctx) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var user = await db.Users.Where(x => x.Id == uid).FirstOrDefaultAsync();

            if (user is null) return Api.NotFound("Пользователь не найден");
            
            return Api.Ok(user);
            // нужно вывести еще цех
        });
    }

    static void MapDashBoard(WebApplication app)
    {
        var g = app.MapGroup("/dashboard").WithTags("Dashboard").RequireAuthorization();

        g.MapGet("/kpi", async (AppDbContext db, JwtService jwt, HttpContext ctx) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            //оборудование
            var totalEqCount = await db.Equipment
                .CountAsync(e => e.Workshop.MasterId == uid);
            var brokeEqCount = await db.Equipment
                .CountAsync(e => e.Workshop.ChiefId == uid && e.EqStatus == "в ремонте");
            var eqCountString = totalEqCount + " / " + brokeEqCount;

            //заявки
            var statuses = new[] { "создана",
			"назначена",
			"в работе",
			"ожидает материалов",
			"выполнена",
			"закрыта",
			"отменена" };
            var countActiveOrders = await db.WorkOrders
                .CountAsync(o => o.MasterId == uid && statuses.Contains(o.StatusWo));
            var countActiveOrdersLost = await db.WorkOrders
                .CountAsync(o => o.MasterId == uid && statuses.Contains(o.StatusWo) && o.DateEnd < DateTime.UtcNow || o.DateEnd==null);

            var nowPlanOrders = await db.WorkOrders
                .CountAsync(o => o.DateStart == DateTime.Now && o.MasterId == uid);
            var nowCreateOrders = await db.WorkOrders
                .CountAsync(o => o.DateCreate == DateTime.Now && o.MasterId == uid);

            return Api.Ok(new {
               totalEqCount,
               brokeEqCount,
               eqCountString,
               countActiveOrders,
               countActiveOrdersLost,
               nowPlanOrders,
               nowCreateOrders
        });
                
        }).RequireAuthorization();

        g.MapGet("/active-orders-master", async (JwtService jwt, HttpContext ctx, AppDbContext db) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var orders = await db.WorkOrders
                .Where(x => x.MasterId == uid)
                .OrderByDescending(x => x.DateCreate)
                .Take(10)
                .Select(x => new TableOrderResponse(
                    x.Id.ToString(),
                    x.Eq.Name,
                    x.Priority,
                    x.Priority == "критический" ? ("rgb(255, 0, 0)")
                                : x.Priority == "высокий" ? ("rgb(255, 155, 0)")
                                : x.Priority == "средний" ? ("rgb(255, 255, 0)")
                                : x.Priority == "низкий" ? ("rgb(0, 255, 0)")
                                : "",
                    x.StatusWo,
                    x.StatusWo == "закрыта" ? ("rgb(93, 93, 91)")
                    : x.StatusWo == "отменена" ? ("rgb(255, 0, 0)")
                    : x.StatusWo == "ожидает материалов" ? ("rgb(255, 155, 0)")
                    : x.StatusWo == "в работе" ? ("rgb(255, 255, 0)")
                    : ("rgb(0, 255, 0)"),
                    x.Brigade.Id + " " + x.Brigade.Title,
                    x.DateStart.ToString(),
                    x.Reason,
                    x.Master.Id + " " + x.Master.LastName
                ))
                .ToListAsync();

            return Api.Ok(orders);
        }).RequireAuthorization();

        g.MapGet("/upcoming-to", async (JwtService jwt, HttpContext ctx, AppDbContext db) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var tos = await db.SheduleTos.Where(x => x.Eq.Workshop.MasterId == uid)
                .Select(x => new ScheduleToResponse
                (
                    x.EqId,
                    x.Eq.Name,
                    x.To.Title,
                    x.Date.ToString(),
                    x.Date >= DateOnly.FromDateTime(DateTime.Now) ? "запланировано" : "просрочено",
                    x.Date >= DateOnly.FromDateTime(DateTime.Now) ? null : "rgb(255, 0, 0)"
                )).ToListAsync();

            return Api.Ok(tos);
        }).RequireAuthorization();


        g.MapGet("/history-to/{eqId:int}", async (int eqId, AppDbContext db, JwtService jwt, HttpContext ctx) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var equipment = await db.Equipment
                .Where(e => e.Id == eqId && e.Workshop.Master!.Id == uid)
                .Select(e => new { e.Id, e.Name })
                .FirstOrDefaultAsync();

            if (equipment is null)
                return Api.NotFound("Оборудовавние не найдено");

            var history = await db.SheduleTos
                .Where(x => x.EqId == eqId)
                .OrderByDescending(x => x.Date)
                .Select(x => new HistoryTo(
                    x.Id,
                    x.To.Title,
                    x.Date.ToString()
                ))
                .ToListAsync();

            return Api.Ok(new
            {
                eqId = equipment.Id,
                equipmentName = equipment.Name,
                history
            });
        }).RequireAuthorization();
    }
    static void MapEquipment(WebApplication app)
    {
        var g = app.MapGroup("/equipment").WithTags("Equipment");

        g.MapGet("/", async (string? eqStatus, string? modelStr,  HttpContext ctx, JwtService jwt, AppDbContext db) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            // зелёный - в работе, жёлтый - в ремонте, оранжевый - в простое, серый - выведено

            var equipment = await db.Equipment.Where(x => x.Workshop.MasterId == uid)
                .Select(x => new
                {
                    Id = x.Id.ToString(),
                    x.InventNumber,
                    x.Name,
                    x.Model,
                    x.Manufacture,
                    x.DateStartWork,
                    x.EqStatus,
                    StatusColor = x.EqStatus == "в работе" ? "rgb(0, 255, 0)"
                                : x.EqStatus == "в ремонте" ? "rgb(255, 255, 0)"
                                : x.EqStatus == "в простое" ? "rgb(255, 100, 0)"
                                : x.EqStatus == "выведено" ? "rgb(102, 102, 102)"
                                : null,
                    x.DateStartExp,
                    x.SerialNumber,
                    x.WarrancyTime,
                    Workshop = x.Workshop.Title,
                    x.WorkshopId
                    
                }).ToListAsync();

                

            if (!String.IsNullOrWhiteSpace(eqStatus))
            {
                equipment = equipment.Where(x => x.EqStatus == eqStatus).ToList();
            }
            if (!String.IsNullOrWhiteSpace(modelStr))
            {
                equipment = equipment.Where(x => x.Model!.ToLower().Contains(modelStr.ToLower())).ToList();
            }

            return Api.Ok(equipment);
        }).RequireAuthorization();


        g.MapGet("/{id:int}", async (int id,  HttpContext ctx, JwtService jwt, AppDbContext db) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            // зелёный - в работе, жёлтый - в ремонте, оранжевый - в простое, серый - выведено

            var equipment = await db.Equipment.Where(x => x.Workshop.MasterId == uid && x.Id == id)
                .Select(x => new
                {
                    Id = x.Id.ToString(),
                    x.InventNumber,
                    x.Name,
                    x.Model,
                    x.Manufacture,
                    x.DateStartWork,
                    x.EqStatus,
                    StatusColor = x.EqStatus == "в работе" ? "rgb(0, 255, 0)"
                                : x.EqStatus == "в ремонте" ? "rgb(255, 255, 0)"
                                : x.EqStatus == "в простое" ? "rgb(255, 100, 0)"
                                : x.EqStatus == "выведено" ? "rgb(102, 102, 102)"
                                : null
                    
                }).ToListAsync();

            return Api.Ok(equipment);
        });


        g.MapGet("/work-orders/{eqId:Int}", async (int eqId, HttpContext ctx, JwtService jwt, AppDbContext db) =>
        {

            var orders = await db.WorkOrders
                .Where(x => x.EqId == eqId)
                .OrderByDescending(x => x.DateCreate)
                .Take(10)
                .Select(x => new TableOrderResponse(
                    x.Id.ToString(),
                    x.Eq.Name,
                    x.Priority,
                    x.Priority == "критический" ? ("rgb(255, 0, 0)")
                                : x.Priority == "высокий" ? ("rgb(255, 155, 0)")
                                : x.Priority == "средний" ? ("rgb(255, 255, 0)")
                                : x.Priority == "низкий" ? ("rgb(0, 255, 0)")
                                : "",
                    x.StatusWo,
                    x.StatusWo == "закрыта" ? ("rgb(93, 93, 91)")
                    : x.StatusWo == "отменена" ? ("rgb(255, 0, 0)")
                    : x.StatusWo == "ожидает материалов" ? ("rgb(255, 155, 0)")
                    : x.StatusWo == "в работе" ? ("rgb(255, 255, 0)")
                    : ("rgb(0, 255, 0)"),
                    x.Brigade.Id + " " + x.Brigade.Title,
                    x.DateStart.ToString(),
                    x.Reason,
                    x.Master.Id + " " + x.Master.LastName
                ))
                .ToListAsync();

            return Api.Ok(orders);
        }).RequireAuthorization();


        g.MapPost("/", async (EqRequest eq, AppDbContext db, HttpContext ctx, JwtService jwt) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var ws = await db.Workshops.Where(x => x.Title == eq.Workshop).FirstOrDefaultAsync();
            if (ws is null) return Api.NotFound("Склад не найден");

            var s = new[] {"в работе","в ремонте", "в простое","выведено"};
            if (!s.Contains(eq.EqStatus)) return Api.NotFound("Статус не валиден");

            var e = new Equipment
            {
                InventNumber = eq.InventNumber,
                Name = eq.Name,
                Model = eq.Model,
                SerialNumber = eq.SerialNumber,
                DateStartExp = eq.DateStartExp,
                DateStartWork = eq.DateStartWork,
                Manufacture = eq.Name,
                WarrancyTime = eq.WarrancyTime,
                WorkshopId = ws!.Id,
                Workshop = ws!,
                EqStatus = eq.EqStatus
            };

            await db.Equipment.AddAsync(e);
            await db.SaveChangesAsync(); 
            
            return Api.Created(e, $"equipment/{e.Id}");
        }).RequireAuthorization();

        g.MapDelete("/{id:Int}", async (int id, HttpContext ctx, JwtService jwt, AppDbContext db) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var eq = await db.Equipment.Where(x => x.Workshop.MasterId == uid && x.Id == id).FirstOrDefaultAsync();

            if (eq is null) return Api.NotFound("Оборудование не найдено");  

            var orders = await db.WorkOrders.CountAsync(x => x.EqId == id);
            if (orders != 0) return Api.Conflict("Оборудование нельзя удалить, так как у него есть связанные заявки");

            db.Remove(eq);
            await db.SaveChangesAsync();

            return Api.Ok<object?>(null, "Удалено");
        }).RequireAuthorization();

        g.MapPut("/{id:Int}", async (int id, EqRequest req, JwtService jwt, AppDbContext db, HttpContext ctx) =>
        {
            var eq = await db.Equipment.Where(x => x.Id == id).FirstOrDefaultAsync();
            if (eq == null) Api.NotFound("Оборудование не найдено");

            if (req.DateStartExp     != null) eq.DateStartExp = req.DateStartExp;
            if (req.DateStartWork != null) eq.DateStartWork = req.DateStartWork;
            if (req.Model != null) eq.Model = req.Model;
            if (req.Name != null) eq.Name = req.Name;
            if (req.Manufacture != null) eq.Manufacture = req.Manufacture;
            if (req.SerialNumber != null) eq.SerialNumber = req.SerialNumber;
            if (req.EqStatus != null)
            {
                var s = new[] {"в работе","в ремонте", "в простое","выведено"};
                if (!s.Contains(req.EqStatus)) return Api.NotFound("Статус не валиден");
                eq.EqStatus = req.EqStatus;
            } 
            if (req.Workshop != null)
            {
                var wid =  await db.Workshops.Where(x => x.Title == req.Workshop)
                                                                .FirstOrDefaultAsync();
                if (wid == null) return Api.NotFound("Склад не найден");
                eq.WorkshopId = wid.Id;
            }

            await db.SaveChangesAsync();
            return Api.Ok(eq.Id, $"изменено оборудование {eq.Id}");
        }).RequireAuthorization();

    }

    static void MapTypesTO(WebApplication app)
    {
        var g = app.MapGroup("/types-to").WithTags("TypesTO").RequireAuthorization();

        g.MapGet("/", async (AppDbContext db) =>
        {
            var types = await db.TypeTos.Select(x => new
            {
                x.Id,
                x.Title,
                x.Description,
                x.Interval
            }).ToListAsync();

            return Api.Ok(types);
        });

        g.MapDelete("/{id:Int}", async (int id, AppDbContext db) =>
        {
            var active = await db.SheduleTos.CountAsync(x => x.To.Id == id);
            if (active != 0) return Api.Conflict("Не возможно удалить вид ТО. Есть активные записи");

            var to = await db.TypeTos.Where(x => x.Id == id).FirstOrDefaultAsync();
            if (to == null) return Api.NotFound("Вид ТО не найден");

            db.TypeTos.Remove(to);
            await db.SaveChangesAsync();
            return Api.Ok("Вид ТО успешно удален");
        });


        g.MapPost("/", async (TypeToRequest req, AppDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(req.Title))
                return Api.BadRequest("Название вида ТО обязательно");

            var exists = await db.TypeTos.AnyAsync(x => x.Title == req.Title);
            if (exists) return Api.Conflict("Вид ТО с таким названием уже существует");

            var type = new TypeTo
            {
                Title = req.Title,
                Description = req.Description,
                Interval = req.Interval
            };

            db.TypeTos.Add(type);
            await db.SaveChangesAsync();

            return Api.Ok(new
            {
                type.Id,
                type.Title,
                type.Description,
                type.Interval
            });
        });

        g.MapPut("/{id:Int}", async (int id, TypeToRequest req, AppDbContext db) =>
        {
            var type = await db.TypeTos.Where(x => x.Id == id).FirstOrDefaultAsync();
            if (type == null) return Api.NotFound("Данный вид ТО не найден");

            if (req.Title != null)
            {
                var exists = await db.TypeTos.AnyAsync(x => x.Title == req.Title);
                if (exists) return Api.Conflict("Вид ТО с таким названием уже существует");
                type.Title = req.Title;
            }

            if (req.Description != null)
            {
                type.Description = req.Description;
            }
              if (req.Interval != null)
            {
                type.Interval = req.Interval;
            }

            await db.SaveChangesAsync();

            return Api.Ok(type);
        });
    }



    static void MapSchedule(WebApplication app)
    {
        var g = app.MapGroup("/Shedule-to").WithTags("Shedule TO").RequireAuthorization();

        g.MapGet("/calendar-to", async ([AsParameters] sheduleFiltersRequest req, JwtService jwt, AppDbContext db, HttpContext ctx) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var orders = await db.SheduleTos
                .Include(x => x.To).
                Include(x => x.Brigade).Include(x => x.Eq)
                .Where(x => x.Eq.Workshop.MasterId == uid)
                .ToListAsync();

            var stat = new[] {"запланировано", "назначено",
															"выполняется",
															"выполнено",
															"отменено",
															"просрочено"};

            if (req.typeTo != null)
            {
                var hasTypeTo =  await db.TypeTos.AnyAsync(x => x.Title == req.typeTo);
                if (!hasTypeTo) return Api.Conflict("Код типа ТО не валиден");
            }

            if (req.status != null)
            {
                if (!stat.Contains(req.status)) return Api.Conflict("Статус не валиден");
                orders = orders.Where(x => x.StatusTo == req.status).ToList();
            }
            if (req.typeTo != null)
            {
                orders = orders.Where(x => x.To.Title == req.typeTo).ToList();
            }
            if (req.dateStart != null)
            {
                orders = orders.Where(x => x.Date >= req.dateStart.Value).ToList();
            }
            if (req.dateEnd != null)
            {
                orders = orders.Where(x => x.Date <= req.dateEnd.Value).ToList();
            }

            var res = orders.Select(x => new
            {
                x.Id,
                x.Date,
                x.ToId,
                x.BrigadeId,
                x.EqId,
                x.StatusTo,
                StatusColor = x.StatusTo == "отменено" || x.StatusTo == "просрочено" ? "rgb(255, 0, 0)"
                    : "rgb(0, 255, 0)",
                ToTitle = x.To.Title,
                BrigadeName = x.Brigade.Title,
                EqName = x.Eq.Name
            });

            return Api.Ok(res);
        }).RequireAuthorization();


        // •	Кнопка «Добавить запись ТО» - открывает модальное окно с формой для добавления планового ТО.
        //  Поля формы: оборудование (выбор из списка с поиском), вид ТО (выпадающий список),
        //   плановая дата (выбор даты, должна быть не ранее текущей даты),
        //  бригада (опционально, выбор из списка). При сохранении клиент добавляет запись в график
        g.MapPost("/", async (SheduleToRequest req, JwtService jwt, HttpContext ctx, AppDbContext db) =>
        {
            var hasEq = await db.TypeTos.AnyAsync(x => x.Id == req.ToId);
            var hasBrig = await db.Brigades.AnyAsync(x => x.Id == req.BrigadeId);

            if (!hasEq) return Api.Conflict("Оборудование не найдено");
            if (!hasBrig) return Api.Conflict("Бригада не найдена");

            var newOrder = new SheduleTo()
            {
                Date = req.Date,
                ToId = req.ToId,
                BrigadeId = req.BrigadeId,
                EqId = req.EqId
            };

            await db.SheduleTos.AddAsync(newOrder);
            await db.SaveChangesAsync();
            return Api.Ok(newOrder, "Запись графика успешно создана");
        }).RequireAuthorization();

        

         //•	Кнопка «Создать заявку» в строке записи графика - автоматически создаёт заявку на основе записи графика,
        //  заполняя все поля (оборудование, вид ТО, плановые даты, описание по умолчанию из шаблона).
        // При успешном создании клиент открывает карточку созданной заявки.

        g.MapPost("/{sheduleToId:Int}/work-order", async (int sheduleToId, WorkOrderRequest req, JwtService jwt, AppDbContext db, HttpContext ctx) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var shed = await db.SheduleTos.Where( x => x.Id == sheduleToId).FirstOrDefaultAsync();

            var brigadeId = await db.SheduleTos.Where(x => x.Id == sheduleToId).Select(x => x.BrigadeId).FirstOrDefaultAsync();
            var eqId = await db.SheduleTos.Where(x => x.Id == sheduleToId).Select(x => x.EqId).FirstOrDefaultAsync();

            var prior = new[] {"низкий", "средний", "высокий", "критический"};
            var stat = new[] {"создана",
			"назначена",
			"в работе",
			"ожидает материалов",
			"выполнена",
			"закрыта",
			"отменена"};
            var type = new[] {"плановая", "аварийная", "текущая"};

            if (!prior.Contains(req.Priority)) return Api.Conflict("Некорректное значение приоритета");
            if (!stat.Contains(req.StatusWo)) return Api.Conflict("Некорректное значение статуса");
            if (!type.Contains(req.TypeWo)) return Api.Conflict("Некорректное значение типа");

            if (req.dateStart < DateTime.Today) return Api.Conflict("Дата начала не может быть раньше чем сегодня");
            if (req.dateStart > req.dateEnd) return Api.Conflict("Дата начала не может быть позже чем дата окончания");

            if (req.TypeWo != "аварийная" && req.Reason != null) return Api.Conflict("Причина указывается толко для аварийных заявок");

            var newOrder = new WorkOrder()
            {
                TypeWo = req.TypeWo,
                Priority = req.Priority,
                StatusWo = req.StatusWo,
                DateCreate = DateTime.Now,
                Reason = req.Reason,
                MasterId = uid,
                BrigadeId = brigadeId,
                EqId = eqId,
                PlanDateStart = req.dateStart,
                PlanDateEnd = req.dateEnd
            };

            await db.WorkOrders.AddAsync(newOrder);
            await db.SaveChangesAsync();
            return Api.Created(newOrder, $"/calendar-to/work-order/{newOrder.Id}");
        });

        
    }

    static void MapWO(WebApplication app)
    {
        var g = app.MapGroup("/work-orders").WithTags("Work Orders").RequireAuthorization();

         g.MapPost("/", async (FullWorkOrderRequest req, JwtService jwt, AppDbContext db, HttpContext ctx) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var prior = new[] {"низкий", "средний", "высокий", "критический"};
            var stat = new[] {"создана",
			"назначена",
			"в работе",
			"ожидает материалов",
			"выполнена",
			"закрыта",
			"отменена"};
            var type = new[] {"плановая", "аварийная", "текущая"};

            if (!prior.Contains(req.Priority)) return Api.Conflict("Некорректное значение приоритета");
            if (!stat.Contains(req.StatusWo)) return Api.Conflict("Некорректное значение статуса");
            if (!type.Contains(req.TypeWo)) return Api.Conflict("Некорректное значение типа");

            if (req.dateStart < DateTime.Today) return Api.Conflict("Дата начала не может быть раньше чем сегодня");
            if (req.dateStart > req.dateEnd) return Api.Conflict("Дата начала не может быть позже чем дата окончания");

            if (req.TypeWo != "аварийная" && req.Reason != null) return Api.Conflict("Причина указывается толко для аварийных заявок");

            var newOrder = new WorkOrder()
            {
                TypeWo = req.TypeWo,
                Priority = req.Priority,
                StatusWo = req.StatusWo,
                DateCreate = DateTime.Now,
                Reason = req.Reason,
                MasterId = uid,
                BrigadeId = req.brigadeId,
                EqId = req.EqId,
                PlanDateStart = req.dateStart,
                PlanDateEnd = req.dateEnd
            };

            await db.WorkOrders.AddAsync(newOrder);
            await db.SaveChangesAsync();
            return Api.Created(newOrder, $"/work-order/{newOrder.Id}");
        });

        g.MapPost("/{id:Int}/enter-brigade", async (int id, int brigadeId, JwtService jwt, HttpContext ctx, AppDbContext db) =>
        {
            var order = await db.WorkOrders.Where(x => x.Id == id).FirstOrDefaultAsync();

            if (order is null) return Api.NotFound("Заявка не найдена");

            if (order!.Brigade != null) return Api.Conflict("На эту заявку бригада уже назначена");

            var brigWork = await db.BrigadeShedules.AnyAsync(x => (x.StartDate > DateOnly.FromDateTime(order.PlanDateStart!.Value) 
            && x.EndDate < DateOnly.FromDateTime(order.PlanDateEnd!.Value)) || (x.StartDate < DateOnly.FromDateTime(order.PlanDateStart!.Value)
            && x.EndDate > DateOnly.FromDateTime(order.PlanDateEnd!.Value)));

            if (brigWork) return Api.Conflict("У бригады есть пересекающиеся заявки");

            order.BrigadeId = brigadeId;

            order.StatusWo = "назначена";

            await db.SaveChangesAsync();

            return Api.Ok(order, $"Бригада {order.BrigadeId} назначена на заявку {order.Id}");
        });

        g.MapPut("/{id:Int}/complete", async (int id, JwtService jwt, HttpContext ctx, AppDbContext db) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var role = await db.Users.Where(x => x.Id == uid).Select(x => x.Role).FirstOrDefaultAsync();
            if (role != "master") return Api.Conflict("Вы не являетесь мастером");

            var order = await db.WorkOrders.Where(x => x.Id == id).FirstOrDefaultAsync();

            var material = await db.MaterialsWorkOrders
            .Where(x => x.WorkOrderId == id)
            .Select(x => new {x.Material, x.Quantity}).ToListAsync();

            foreach(var item in material)
            {
                item.Material.QuantityInStock -= item.Quantity;
                var hist = new MaterialHistory(){
                        MaterialId = item.Material.Id,
                        Date = DateTime.Now,
                        Cost = item.Material.Cost
                };

                await db.MaterialHistories.AddAsync(hist);
            }

            order.StatusWo = "выполнена";
            await db.SaveChangesAsync();

            return Api.Ok(order, $"Задача {order.Id} успешно завершена мастером {uid}");
        });



        g.MapPut("/{id:Int}/close", async (int id, JwtService jwt, HttpContext ctx, AppDbContext db) =>
        {
            //Нужно пересчитывать время простоя оборудования

            var uid = jwt.GetUserId(ctx.User);

            var role = await db.Users.Where(x => x.Id == uid).Select(x => x.Role).FirstOrDefaultAsync();
            if (role != "master") return Api.Conflict("Вы не являетесь мастером");

            var order = await db.WorkOrders.Where(x => x.Id == id).FirstOrDefaultAsync();

            if (order.StatusWo != "выполнена") return Api.Conflict("Задача еще не выполнена");


            order.StatusWo = "закрыта";

            var downtime = CalculateTime.calculateDowntimeHours(order.DateStart, order.DateEnd);

            order.DowntimeHours+= downtime;

            await db.SaveChangesAsync();

            return Api.Ok(order, $"Задача {order.Id} успешно закрыта мастер {uid} / Время простоя оборудования - {downtime}");
        });

        


    }


    static void MapBrigades(WebApplication app)
    {
        var g = app.MapGroup("/brigades").WithTags("Brigades").RequireAuthorization();

        g.MapGet("/", async (AppDbContext db, JwtService jwt, HttpContext ctx) =>
        {
            var uid = jwt.GetUserId(ctx.User);

            var brigades = await db.Brigades.Select(x => new{
                x.Id,
                x.Title}).ToListAsync();

            return Api.Ok(brigades);

        });

        g.MapGet("/roster", async (AppDbContext db, JwtService jwt, HttpContext ctx) =>
        {
            // надо проверять чтобы бригада была нужного цеха
            var uid = jwt.GetUserId(ctx.User);

            var workshop = await db.Workshops.FirstOrDefaultAsync(x => x.MasterId == uid);

            var brigades = await db.Brigades
                .Where(
                    x => x.Workshops.Any(w => w.Id == workshop.Id)
                ).Select(x => new
                {
                    x.Id,
                    x.Title,
                    
                }).ToListAsync();


            return Api.Ok(brigades);
        });
            
        
    }

    static void MapMatherials(WebApplication app)
    {
        var g = app.MapGroup("/matherial").WithTags("Matherial").RequireAuthorization();

        g.MapGet("/work-order/{id:Int}", async (int id, JwtService jwt, HttpContext ctx, AppDbContext db) =>
        {
            var m = await db.MaterialsWorkOrders
                .Include(x => x.Material)
                .Where(x => x.WorkOrderId == id)
                .Select(x => new MaterialRequest(
                    x.MaterialId,
                    x.Material.Name,
                    x.Quantity,
                    x.Material.Cost
                )  
                ).ToListAsync();

            return Api.Ok(m);
        });


        g.MapGet("/", async (JwtService jwt, HttpContext ctx, AppDbContext db) =>
        {
            var m = await db.Materials
                .Select(x => new Materials(
                    x.Id,
                    x.Name,
                    x.UnitName,
                    x.QuantityInStock,
                    x.MinQuantity,
                    x.Cost,
                    x.ShelfInStock,
                    x.CellInStock
                )  
                ).ToListAsync();

            return Api.Ok(m);
        });
    }

}

public record MaterialRequest(int MaterialId, string Name, decimal quantity, decimal Cost);

public record Materials(int Id, string Name, string UnitName, decimal QuantityInStock,
 decimal MinQuantity, decimal Cost, string ShelfInStock, string CellInStock);
    





