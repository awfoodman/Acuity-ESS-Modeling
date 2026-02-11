using Microsoft.EntityFrameworkCore;
using Acuity.EssModeling.Data;
using Acuity.EssModeling.Data.Entities;

namespace Acuity.EssModeling.Services;

public class ProjectService
{
    private readonly IDbContextFactory<EssModelingDbContext> _dbFactory;

    public ProjectService(IDbContextFactory<EssModelingDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<List<Project>> GetAllAsync()
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await db.Projects
            .Include(p => p.MicrogridConfig)
            .Include(p => p.Datasets)
            .Include(p => p.ModelVersions)
            .AsSplitQuery()
            .OrderByDescending(p => p.CreatedUtc)
            .ToListAsync();
    }

    public async Task<Project?> GetByIdAsync(int id)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await db.Projects
            .Include(p => p.MicrogridConfig)
            .Include(p => p.UtilityRate)
                .ThenInclude(r => r!.Periods)
            .Include(p => p.Datasets)
            .Include(p => p.ModelVersions.OrderBy(v => v.VersionNumber))
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Id == id);
    }

    public async Task<Project> CreateAsync(string name, string description = "")
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var project = new Project
        {
            Name = name,
            Description = description,
            CreatedUtc = DateTime.UtcNow
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    public async Task UpdateAsync(Project project)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        project.UpdatedUtc = DateTime.UtcNow;
        db.Projects.Update(project);
        await db.SaveChangesAsync();
    }

    public async Task DeleteAsync(int id)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var project = await db.Projects.FindAsync(id);
        if (project != null)
        {
            db.Projects.Remove(project);
            await db.SaveChangesAsync();
        }
    }

    public async Task SaveMicrogridConfigAsync(MicrogridConfig config)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var existing = await db.MicrogridConfigs.FirstOrDefaultAsync(c => c.ProjectId == config.ProjectId);
        if (existing != null)
        {
            db.Entry(existing).CurrentValues.SetValues(config);
        }
        else
        {
            db.MicrogridConfigs.Add(config);
        }
        await db.SaveChangesAsync();
    }

    public async Task SaveUtilityRateAsync(UtilityRate rate)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        var existing = await db.UtilityRates
            .Include(r => r.Periods)
            .FirstOrDefaultAsync(r => r.ProjectId == rate.ProjectId);

        if (existing != null)
        {
            db.RatePeriods.RemoveRange(existing.Periods);
            db.Entry(existing).CurrentValues.SetValues(rate);
            existing.Periods = rate.Periods;
        }
        else
        {
            db.UtilityRates.Add(rate);
        }
        await db.SaveChangesAsync();
    }

    public async Task DeleteDatasetAsync(int datasetId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        // Delete data points first (bulk), then the dataset record
        await db.IntervalDataPoints
            .Where(dp => dp.DatasetId == datasetId)
            .ExecuteDeleteAsync();
        await db.IntervalDatasets
            .Where(d => d.Id == datasetId)
            .ExecuteDeleteAsync();
    }

    public async Task DeleteModelVersionAsync(int versionId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        await db.ModelVersions
            .Where(v => v.Id == versionId)
            .ExecuteDeleteAsync();
    }
}
