using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SDOC.Application.Dto.DimDtos;
using SDOC.Application.Interfaces.IRepository;
using SDOC.Application.Interfaces.IServices;
using SDOC.Application.Result;
using SDOC.Domain.Entities.Dwh.Dimensions;
using SDOC.Domain.Entities.Dwh.Facts;
using SDOC.Persitences.Context;
using System.Globalization;
using System.Linq;

namespace SDOC.Persitences.Repositories
{
    public class DwhRepository : IDwhRepository
    {
        private readonly OlapOpinionsContext _context;
        private readonly ILogger<DwhRepository> _logger;
        private readonly IErrorNotificationService _errorNotificationService;

        public DwhRepository(OlapOpinionsContext context, ILogger<DwhRepository> logger, IErrorNotificationService errorNotificationService)
        {
            _context = context;
            _logger = logger;
            _errorNotificationService = errorNotificationService;
        }

        public async Task<ServiceResult> DimensionsLoader(DimDtos dimDtos)
        {
            var result = new ServiceResult();

            try
            {
                var cleanResult = await CleanDimensionTables();
                if (!cleanResult.IsSuccess)
                {
                    _logger.LogError(cleanResult.Message);
                    return cleanResult;
                }
                var webReviews = dimDtos.WebReviews;
                var surveys = dimDtos.Surveys;
                var socialComments = dimDtos.SocialComments;


                var timeDates = webReviews
                    .Select(w => w.Fecha.Date)
                    .Concat(surveys
                    .Select(s => s.Fecha.Date))
                    .Concat(socialComments
                    .Select(sc => sc.Date.Date))
                    .Distinct()
                    .ToList();

                var times = timeDates
                    .Select(d => new DimTime
                    {
                        TimeSK = int.Parse(d.ToString("yyyyMMdd")),
                        Date = d,
                        Year = d.Year,
                        Month = (byte)d.Month,
                        MonthName = d.ToString("MMMM", new CultureInfo("es-ES")),
                        Day = (byte)d.Day,
                        DayName = d.ToString("dddd", new CultureInfo("es-ES")),
                        Quarter = (byte)((d.Month - 1) / 3 + 1),
                        WeekOfYear = (byte)ISOWeek.GetWeekOfYear(d)
                    })
                    .GroupBy(t => t.TimeSK)
                    .Select(g => g.First())
                    .ToList();

                await _context.DimTimes.AddRangeAsync(times);



                var categoryNames = webReviews
                    .Where(w => !string.IsNullOrWhiteSpace(w.CategoryName))
                    .Select(w => w.CategoryName!.Trim())
                    .Distinct()
                    .ToList();

                
                const string DefaultCategoryName = "Sin categoría";
                if (!categoryNames.Contains(DefaultCategoryName))
                {
                    categoryNames.Add(DefaultCategoryName);
                }

                
                var dimCategories = categoryNames
                    .Select(name => new DimCategory
                    {
                        CategoryName = name
                    })
                    .ToList();

                await _context.DimCategories.AddRangeAsync(dimCategories);
                await _context.SaveChangesAsync();

                var categoryLookup = await _context.DimCategories
                    .ToDictionaryAsync(c => c.CategoryName, c => c.CategorySK);

                // Conseguir el SK de "Sin categoría" para usarlo como fallback
                var defaultCategorySk = categoryLookup[DefaultCategoryName];
                
                var productRowsWeb = webReviews
                    .Select(w => new
                    {
                        w.ProductId,
                        ProductName = string.IsNullOrWhiteSpace(w.ProductName)
                                        ? $"Producto {w.ProductId}"
                                        : w.ProductName!.Trim(),
                        CategoryName = string.IsNullOrWhiteSpace(w.CategoryName)
                                        ? "Sin categoría"
                                        : w.CategoryName!.Trim()
                    });
                var productRowsSurvey = surveys
                    .Select(s => new
                    {
                        ProductId = s.IdProducto,
                        ProductName = $"Producto {s.IdProducto}",
                        CategoryName = DefaultCategoryName
                    });

                var productRowsSocial = socialComments
                    .Select(sc => new
                    {
                        ProductId = sc.ProductId,
                        ProductName = $"Producto {sc.ProductId}",
                        CategoryName = DefaultCategoryName
                    });

                var productRows = productRowsWeb
                    .Concat(productRowsSurvey)
                    .Concat(productRowsSocial)
                    .GroupBy(p => p.ProductId)
                    .Select(g => g.First())
                    .ToList();




                var dimProducts = productRows
                    .Select(p =>
                    {
                        // Intentar mapear la categoría por nombre
                        if (!categoryLookup.TryGetValue(p.CategoryName, out var catSk))
                        {
                            
                            catSk = defaultCategorySk;
                        }

                        return new DimProduct
                        {
                            ProductName = p.ProductName,
                            CategorySK = catSk
                        };
                    })
                    .ToList();

                // Guardar productos
                await _context.DimProducts.AddRangeAsync(dimProducts);


                var clientRowsWeb = webReviews
                    .Where(w => w.ClientId.HasValue)
                    .Select(w => new
                    {
                        Id = w.ClientId!.Value,
                        Name = string.IsNullOrWhiteSpace(w.ClientName)
                                    ? $"Cliente {w.ClientId}"
                                    : w.ClientName!.Trim(),
                        Last = w.LastName ?? string.Empty,
                        Email = w.Email ?? string.Empty
                    });

                
                var clientRowsSurvey = surveys
                    .Select(s => new
                    {
                        Id = s.IdCliente,
                        Name = $"Cliente {s.IdCliente}",
                        Last = string.Empty,
                        Email = string.Empty
                    });

                
                var clientRowsSocial = socialComments
                    .Where(sc => sc.ClientId.HasValue)
                    .Select(sc => new
                    {
                        Id = sc.ClientId!.Value,
                        Name = $"Cliente {sc.ClientId}",
                        Last = string.Empty,
                        Email = string.Empty
                    });

                
                var clientRows = clientRowsWeb
                    .Concat(clientRowsSurvey)
                    .Concat(clientRowsSocial)
                    .GroupBy(c => c.Id)
                    .Select(g => g.First())
                    .ToList();

                var dimClients = clientRows
                    .Select(c => new DimClient
                    {
                        ClientName = c.Name,
                        LastName = c.Last,
                        Email = c.Email,
                        Country = string.Empty
                    })
                    .ToList();

                await _context.DimClients.AddRangeAsync(dimClients);



                var sourcesFromSurvey = surveys
                    .Select(s => NormalizeSourceName(s.Fuente))
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Select(name => new DimSource
                    {
                        SourceName = name!,
                        SourceType = "Survey"
                    });


                var sourcesFromSocial = socialComments
                    .Select(s => NormalizeSourceName(s.Source))
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Select(name => new DimSource
                    {
                        SourceName = name!,
                        SourceType = "Social"
                    });


                var sourcesFromWeb = webReviews
                    .Select(w => new
                    {
                        Name = NormalizeSourceName(w.FuenteNombre),
                        Type = NormalizeSourceType(w.TipoFuenteDesc, "Web")
                    })
                    .Where(x => !string.IsNullOrEmpty(x.Name))
                    .Select(x => new DimSource
                    {
                        SourceName = x.Name!,
                        SourceType = x.Type
                    });

                var allSources = sourcesFromSurvey
                    .Concat(sourcesFromSocial)
                    .Concat(sourcesFromWeb)
                    .GroupBy(s => s.SourceName)     
                    .Select(g => g.First())
                    .ToList();

                await _context.DimSources.AddRangeAsync(allSources);



                var classesFromSurvey = surveys
                    .Select(s => s.Clasificacion?.Trim())
                    .Where(c => !string.IsNullOrEmpty(c))
                    .Distinct()
                    .Select(text =>
                    {
                        
                        var code = BuildClassCode(text!);
                                                
                        return new DimClass
                        {
                            ClassCode = code,
                            ClassName = code
                        };
                    });

                var classesFromWeb = webReviews
                    .Select(w => w.ClassId)
                    .Distinct()
                    .Select(id =>
                    {
                        string code = id switch
                        {
                            1 => "NEU",
                            2 => "NEG",
                            3 => "POS",
                            _ => "UNK"
                        };

                        return new DimClass
                        {
                            ClassCode = code,
                            ClassName = code
                        };
                    });

                var allClasses = classesFromSurvey
                    .Concat(classesFromWeb)
                    .GroupBy(c => c.ClassCode)
                    .Select(g => g.First())
                    .ToList();

                await _context.DimClasses.AddRangeAsync(allClasses);

                
                await _context.SaveChangesAsync();

                result.IsSuccess = true;
                result.Message = "Dimensiones cargadas correctamente.";
            }
            catch (Exception ex)
            {
                var msg = $"Error cargando las dimensiones del DWH SDOC";
                _logger.LogError(ex, msg);
                result.IsSuccess = false;

                await _errorNotificationService.NotifySourceErrorAsync(
                    sourceName: "DWH Loader",
                    errorMessage: msg,
                    exception: ex);
                throw;
            }

            return result;

        }

        public async Task<ServiceResult> FactLoader(DimDtos dimDtos)
        {
            var result = new ServiceResult();

            try
            {
                var webReviews = dimDtos.WebReviews;
                var surveys = dimDtos.Surveys;
                var socialComments = dimDtos.SocialComments;

                
                await _context.Opiniones.ExecuteDeleteAsync();
                await _context.SaveChangesAsync();

                

                var timeLookup = await _context.DimTimes
                    .AsNoTracking()
                    .ToDictionaryAsync(t => t.Date.Date, t => t.TimeSK);


                var productNameById = webReviews
                    .Select(w => new
                    {
                        w.ProductId,
                        ProductName = string.IsNullOrWhiteSpace(w.ProductName)
                            ? $"Producto {w.ProductId}"
                            : w.ProductName!.Trim()
                    })
                    .Concat(surveys.Select(s => new
                    {
                        ProductId = s.IdProducto,
                        ProductName = $"Producto {s.IdProducto}"
                    }))
                    .Concat(socialComments.Select(sc => new
                    {
                        ProductId = sc.ProductId,
                        ProductName = $"Producto {sc.ProductId}"
                    }))
                    .GroupBy(x => x.ProductId)
                    .ToDictionary(g => g.Key, g => g.First().ProductName);

                var productLookup = await _context.DimProducts
                    .AsNoTracking()
                    .ToDictionaryAsync(p => p.ProductName, p => p.ProductSK);


                var clientNameById = webReviews
                    .Where(w => w.ClientId.HasValue)
                    .Select(w => new
                    {
                        Id = w.ClientId!.Value,
                        Name = string.IsNullOrWhiteSpace(w.ClientName)
                            ? $"Cliente {w.ClientId}"
                            : w.ClientName!.Trim()
                    })
                    .Concat(surveys.Select(s => new
                    {
                        Id = s.IdCliente,
                        Name = $"Cliente {s.IdCliente}"
                    }))
                    .Concat(socialComments
                        .Where(sc => sc.ClientId.HasValue)
                        .Select(sc => new
                        {
                            Id = sc.ClientId!.Value,
                            Name = $"Cliente {sc.ClientId}"
                        }))
                    .GroupBy(x => x.Id)
                    .ToDictionary(g => g.Key, g => g.First().Name);

                var clientLookup = await _context.DimClients
                    .AsNoTracking()
                    .ToDictionaryAsync(c => c.ClientName, c => c.ClientSK);

                
                var allSources = await _context.DimSources
                    .AsNoTracking()
                    .ToListAsync();

                var sourceSurveyLookup = allSources
                    .Where(s => s.SourceType == "Survey")
                    .ToDictionary(s => s.SourceName, s => s.SourceSK);

                var sourceSocialLookup = allSources
                    .Where(s => s.SourceType == "Social")
                    .ToDictionary(s => s.SourceName, s => s.SourceSK);

                var sourceWebLookup = allSources
                    .Where(s => s.SourceType == "WebReview")
                    .ToDictionary(s => s.SourceName, s => s.SourceSK);

                var classLookup = await _context.DimClasses
                    .AsNoTracking()
                    .ToDictionaryAsync(c => c.ClassCode, c => c.ClassSk);

                

                // ---------- WEB REVIEWS ----------
                var factsFromWeb = webReviews
                    .Select(w => new
                    {
                        W = w,
                        Date = w.Fecha.Date,
                        ProductId = w.ProductId,
                        ClientId = w.ClientId,
                        SourceName = NormalizeSourceName(
                            string.IsNullOrWhiteSpace(w.FuenteNombre)
                                ? "WebReviews"
                                : w.FuenteNombre
                        ),
                        ClassCode = w.ClassId switch
                        {
                            1 => "NEU",
                            2 => "NEG",
                            3 => "POS",
                            _ => "UNK"
                        }
                    })
                    .Where(x =>
                           x.SourceName != null
                        && timeLookup.ContainsKey(x.Date)
                        && productNameById.ContainsKey(x.ProductId)
                        && x.ClientId.HasValue
                        && clientNameById.ContainsKey(x.ClientId.Value)
                        && sourceWebLookup.ContainsKey(x.SourceName)
                        && classLookup.ContainsKey(x.ClassCode))
                    .Select(x =>
                    {
                        var productName = productNameById[x.ProductId];
                        var clientName = clientNameById[x.ClientId!.Value];

                        return new FactOpinions
                        {
                            TimeSK = timeLookup[x.Date],
                            ProductSK = productLookup[productName],
                            ClientSK = clientLookup[clientName],
                            SourceSK = sourceWebLookup[x.SourceName],
                            ClassSk = (short)classLookup[x.ClassCode],
                            SatisfactionScore = 0
                        };
                    });

                var factsFromSurveys = surveys
                    .Select(s => new
                    {
                        S = s,
                        Date = s.Fecha.Date,
                        ProductId = s.IdProducto,
                        ClientId = s.IdCliente,
                        SourceName = NormalizeSourceName(s.Fuente),
                        ClassCode = BuildClassCode(s.Clasificacion ?? string.Empty)
                    })
                    .Where(x =>
                           x.SourceName != null
                        && timeLookup.ContainsKey(x.Date)
                        && productNameById.ContainsKey(x.ProductId)
                        && clientNameById.ContainsKey(x.ClientId)
                        && sourceSurveyLookup.ContainsKey(x.SourceName)
                        && classLookup.ContainsKey(x.ClassCode))
                    .Select(x =>
                    {
                        var productName = productNameById[x.ProductId];
                        var clientName = clientNameById[x.ClientId];

                        return new FactOpinions
                        {
                            TimeSK = timeLookup[x.Date],
                            ProductSK = productLookup[productName],
                            ClientSK = clientLookup[clientName],
                            SourceSK = sourceSurveyLookup[x.SourceName],
                            ClassSk = (short)classLookup[x.ClassCode],
                            SatisfactionScore = (short)x.S.PuntajeSatisfaccion
                        };
                    });

                // ---------- SOCIAL COMMENTS ----------
                var factsFromSocial = socialComments
                    .Select(sc => new
                    {
                        SC = sc,
                        Date = sc.Date.Date,
                        ProductId = sc.ProductId,
                        ClientId = sc.ClientId,
                        SourceName = NormalizeSourceName(sc.Source),
                        ClassCode = BuildClassCode(sc.ClassCode ?? string.Empty)
                    })
                    .Where(x =>
                           x.SourceName != null
                        && timeLookup.ContainsKey(x.Date)
                        && productNameById.ContainsKey(x.ProductId)
                        && x.ClientId.HasValue
                        && clientNameById.ContainsKey(x.ClientId.Value)
                        && sourceSocialLookup.ContainsKey(x.SourceName)
                        && classLookup.ContainsKey(x.ClassCode))
                    .Select(x =>
                    {
                        var productName = productNameById[x.ProductId];
                        var clientName = clientNameById[x.ClientId!.Value];

                        return new FactOpinions
                        {
                            TimeSK = timeLookup[x.Date],
                            ProductSK = productLookup[productName],
                            ClientSK = clientLookup[clientName],
                            SourceSK = sourceSocialLookup[x.SourceName],
                            ClassSk = (short)classLookup[x.ClassCode],
                            SatisfactionScore = 0
                        };
                    });

                

                var allFacts = factsFromWeb
                    .Concat(factsFromSurveys)
                    .Concat(factsFromSocial)
                    .ToList();

                if (allFacts.Any())
                {
                    await _context.Opiniones.AddRangeAsync(allFacts);
                    await _context.SaveChangesAsync();
                }

                result.IsSuccess = true;
                result.Message = $"Hechos cargados correctamente. Total: {allFacts.Count}.";
            }
            catch (Exception ex)
            {
                var msg = "Error cargando los hechos del DWH SDOC";
                _logger.LogError(ex, msg);
                result.IsSuccess = false;

                await _errorNotificationService.NotifySourceErrorAsync(
                    sourceName: "DWH Fact Loader",
                    errorMessage: msg,
                    exception: ex);
            }

            return result;
        }

        private async Task<ServiceResult> CleanDimensionTables()
        {
            var result = new ServiceResult();

            try
            {
                await _context.Opiniones.ExecuteDeleteAsync();
                await _context.DimProducts.ExecuteDeleteAsync();
                await _context.DimCategories.ExecuteDeleteAsync();
                await _context.DimClients.ExecuteDeleteAsync();
                await _context.DimSources.ExecuteDeleteAsync();
                await _context.DimClasses.ExecuteDeleteAsync();
                await _context.DimTimes.ExecuteDeleteAsync();

                await _context.SaveChangesAsync();

                result.IsSuccess = true;
                result.Message = "Dimensiones limpiadas correctamente.";
            }
            catch (Exception ex)
            {
                result.IsSuccess = false;
                result.Message = $"Error limpiando dimensiones: {ex.Message}";
            }

            return result;
        }

        private static string NormalizeSourceName(string? rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                return "Desconocida";

            var n = rawName.Trim().ToLowerInvariant();

            return n switch
            {
                "encuestainterna" or "encuesta interna" or "encuesta" => "EncuestaInterna",
                "webreviews" or "web reviews" or "web" => "WebReviews",
                "facebook" => "Facebook",
                "twitter" => "Twitter",
                "instagram" => "Instagram",
                _ => char.ToUpper(n[0]) + n[1..] // capitaliza simple
            };
        }

        private static string NormalizeSourceType(string? rawType, string origen)
        {
            // origen: "Survey", "Social", "Web"
            if (string.IsNullOrWhiteSpace(rawType))
            {
                return origen switch
                {
                    "Survey" => "Survey",
                    "Social" => "Social",
                    "Web" => "WebReview",
                    _ => "Unknown"
                };
            }

            var t = rawType.Trim().ToLowerInvariant();

            if (t.Contains("social"))
                return "Social";

            if (t.Contains("web"))
                return "WebReview";

            if (t.Contains("encuesta") || t.Contains("survey"))
                return "Survey";

            return origen switch
            {
                "Survey" => "Survey",
                "Social" => "Social",
                "Web" => "WebReview",
                _ => "Unknown"
            };
        }

        private static string BuildClassCode(string rawText)
        {
            if (string.IsNullOrWhiteSpace(rawText))
                return "UNK"; 

            var t = rawText.Trim().ToLowerInvariant();

            return t switch
            {
                "positivo" => "POS",
                "negativo" => "NEG",
                "neutral" => "NEU",

                "pos" => "POS",
                "neg" => "NEG",
                "neu" => "NEU",

                _ => t.Length <= 3
                        ? t.ToUpperInvariant()
                        : t.Substring(0, 3).ToUpperInvariant()
            };
        }

        
    }
}
