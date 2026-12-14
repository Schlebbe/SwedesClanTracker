using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SwedesClanTracker.Api.Controllers;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Api.Tests;

public sealed class TrackerControllerTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task Negative_manual_pet_count_neither_mutates_the_tracked_player_nor_saves(int count)
    {
        await using var db = new TrackerDbContext(new DbContextOptionsBuilder<TrackerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var player = new Player { Username = "Existing", ManualPetOverride = 9 };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.SavingChanges += (_, _) => throw new InvalidOperationException("Invalid input must not trigger a save.");
        var clients = new RunSyncContractTests.Rosters();
        var controller = new TrackerController(db, new TrackerSyncService(db, clients, clients));

        var result = await controller.SetManualPets(player.Id, new SetManualPetRequest(count), default);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(9, player.ManualPetOverride);
        Assert.False(db.ChangeTracker.HasChanges());
    }
}
