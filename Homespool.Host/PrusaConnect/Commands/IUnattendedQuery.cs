namespace Homespool.Host.PrusaConnect.Commands;

/// <summary>
/// A question Homespool may ask a printer on its own account, with nobody's authority behind it -
/// through <see cref="Printing.PrinterCommandService.AskUnattendedAsync"/>, which checks no caller.
/// </summary>
/// <typeparam name="TAnswer">The answer's shape, as for <see cref="ISendableCommand{TAnswer}"/>.</typeparam>
/// <remarks>
/// <para>
/// <b>Every other send acts for somebody.</b> A person's request carries their permission, and the
/// queue lends the authority a print was queued under. Some reads have no such person: the plate of a
/// print started at the panel belongs to no account here, and asking for it when somebody happens to
/// open the page is what put a printer command behind a <c>GET</c>.
/// </para>
/// <para>
/// <b>Only for a question that changes nothing</b>, whose answer reaches a person only through a
/// permission check of its own - the page that shows it still requires
/// <see cref="Homespool.Model.Capability.ViewPrinter"/>. A test holds every implementation to
/// requiring nothing more than that, so a command that acts cannot be marked by mistake.
/// </para>
/// </remarks>
public interface IUnattendedQuery<TAnswer> : ISendableCommand<TAnswer>;
