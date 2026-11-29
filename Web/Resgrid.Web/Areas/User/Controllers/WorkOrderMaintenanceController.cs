using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.WorkOrders;
using Resgrid.Web.Areas.User.Models.WorkOrders;
namespace Resgrid.Web.Areas.User.Controllers
{
    public sealed partial class WorkOrdersController
    {
        private void MaintenanceAvailable() { if (_maintenance == null) throw new WorkOrderException(503, "MaintenanceUnavailable"); }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> CancelPartWitness(string id, string partId, int revision, string reason) { MaintenanceAvailable(); await _maintenance.CancelPartWitnessAsync(Actor, id, partId, revision, reason); return Json(new { id }); }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> PartChoices(string kind, string itemId, int page = 0) { MaintenanceAvailable(); return Json(await _maintenance.InventoryChoicesAsync(Actor, kind, itemId, page)); }
        /// <summary>G6 WE1: technician service schedules (annual, 6-year, hydrostatic) for every serialized asset of an item.</summary>
        [HttpGet]
        public async Task<IActionResult> AssetService()
        {
            MaintenanceAvailable();
            if (!await _access.CanUseMaintenanceAsync(DepartmentId)) throw new WorkOrderException(402, "ReadinessProRequired");
            // The setup creates schedules for the whole department: the same right the POST enforces (Manage work orders, department-wide).
            if (!await _authorization.CanManageAsync(Actor, null)) throw new WorkOrderException(403, "PermissionRequired");
            var departmentTime = Resgrid.Web.Helpers.DepartmentTime.From(ViewData);
            return View("AssetService", new WorkOrderAssetServiceView
            {
                Input = new AssetServiceSetupInput { AnchorLocal = departmentTime.Today.AddDays(30).AddHours(9), TimeZoneId = departmentTime.ZoneId, Presets = new() { AssetServicePreset.AnnualMaintenance } },
                Items = (await _maintenance.InventoryChoicesAsync(Actor, "item")).Items, Choices = await _orders.ChoicesAsync(Actor)
            });
        }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> SetupAssetService(AssetServiceSetupInput input)
        {
            MaintenanceAvailable();
            var result = await _maintenance.SetupAssetServiceAsync(Actor, input);
            return View("AssetService", new WorkOrderAssetServiceView { Input = input, Result = result, Items = (await _maintenance.InventoryChoicesAsync(Actor, "item")).Items, Choices = await _orders.ChoicesAsync(Actor) });
        }
        /// <summary>RF-4: checklist failures recorded too long ago to become work orders and holds unattended.</summary>
        [HttpGet]
        public async Task<IActionResult> FailureReview(int page = 0)
        {
            MaintenanceAvailable();
            return View("FailureReview", new WorkOrderFailureReviewView { Review = await _maintenance.FailureReviewAsync(Actor, page), Page = page, CanWrite = true });
        }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> ResolveFailureReview(string intentId, bool create) { MaintenanceAvailable(); return Json(new { id = await _maintenance.ResolveFailureReviewAsync(Actor, intentId, create) }); }
        [HttpGet]
        public async Task<IActionResult> Recurrences(int page = 0)
        {
            MaintenanceAvailable();
            return View("Recurrences", new WorkOrderRecurrencePageView { Rows = await _maintenance.RecurrencesAsync(Actor, page), Page = page, CanWrite = await _access.CanUseMaintenanceAsync(DepartmentId) });
        }
        [HttpGet]
        public async Task<IActionResult> NewRecurrence()
        {
            MaintenanceAvailable();
            if (!await _access.CanUseMaintenanceAsync(DepartmentId)) throw new WorkOrderException(402, "ReadinessProRequired");
            var choices = await _orders.ChoicesAsync(Actor);
            return View("EditRecurrence", new WorkOrderRecurrenceEditView { Input = new WorkOrderRecurrenceInput { AnchorLocal = Resgrid.Web.Helpers.DepartmentTime.From(ViewData).Today.AddDays(1).AddHours(9), TimeZoneId = Resgrid.Web.Helpers.DepartmentTime.From(ViewData).ZoneId, Template = new WorkOrderInput { RequestId = Guid.NewGuid().ToString("D"), Type = WorkOrderType.Preventive, Content = new WorkOrderContent { Currency = choices.Currency } } }, Choices = choices });
        }
        [HttpGet]
        public async Task<IActionResult> EditRecurrence(string id)
        {
            MaintenanceAvailable();
            if (!await _access.CanUseMaintenanceAsync(DepartmentId)) throw new WorkOrderException(402, "ReadinessProRequired");
            return View("EditRecurrence", new WorkOrderRecurrenceEditView { Input = (await _maintenance.RecurrenceAsync(Actor, id)).Settings, Choices = await _orders.ChoicesAsync(Actor) });
        }
        [HttpGet]
        public async Task<IActionResult> Recurrence(string id, int historyPage = 0)
        {
            MaintenanceAvailable(); return View("Recurrence", new WorkOrderRecurrenceDetailView { Detail = await _maintenance.RecurrenceAsync(Actor, id, historyPage), CanWrite = await _access.CanUseMaintenanceAsync(DepartmentId) });
        }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> SaveRecurrence(WorkOrderRecurrenceInput input, string serviceStart, string serviceEnd)
        {
            MaintenanceAvailable();
            if (!TimeOnly.TryParse(serviceStart, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) || !TimeOnly.TryParse(serviceEnd, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)) throw new WorkOrderException(400, "RecurrenceInvalid");
            input.ServiceStartMinute = start.Hour * 60 + start.Minute; input.ServiceEndMinute = end.Hour * 60 + end.Minute;
            return Json(new { id = await _maintenance.SaveRecurrenceAsync(Actor, input) });
        }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Reading(string id, WorkOrderReadingInput input) { MaintenanceAvailable(); input.ObservedOn = Resgrid.Web.Helpers.DepartmentTime.From(ViewData).ToUtc(input.ObservedOn); await _maintenance.RecordReadingAsync(Actor, id, input); return Json(new { id }); }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Hold(string id, WorkOrderHoldInput input) { MaintenanceAvailable(); await _maintenance.AddHoldAsync(Actor, id, input); return Json(new { id }); }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> ReleaseHold(string id, string holdId, WorkOrderReleaseInput input)
        {
            MaintenanceAvailable();
            if (!(await _maintenance.HoldsAsync(Actor, id)).Any(h => h.Hold.Id == holdId)) throw new WorkOrderException(404, "Unavailable");
            await _maintenance.ReleaseHoldAsync(Actor, holdId, input); return Json(new { id });
        }
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Defer(string id, WorkOrderDeferralInput input) { MaintenanceAvailable(); input.DueOn = Resgrid.Web.Helpers.DepartmentTime.From(ViewData).ToUtc(input.DueOn); await _maintenance.DeferAsync(Actor, id, input); return Json(new { id }); }
    }
}
