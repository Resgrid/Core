using System.Threading.Tasks;

namespace Resgrid.Model.Providers
{
	public interface IOutboundVoiceProvider
	{
		Task<bool> CommunicateCallAsync(string phoneNumber, UserProfile profile, Call call);

		/// <summary>
		/// Places a Twilio voice call that speaks the verification code digits to the user.
		/// </summary>
		Task<bool> SendVoiceVerificationCallAsync(string phoneNumber, string userId, int contactType);

		/// <summary>
		/// Places a Twilio voice call for a communication test. The call plays the test prompt and
		/// gathers a keypress, which is recorded against <paramref name="responseToken"/>.
		/// </summary>
		Task<bool> SendCommunicationTestCallAsync(string phoneNumber, string responseToken);

		/// <summary>
		/// Places a Twilio voice call offering an open shift (Shifts SM5): the call reads the offer and gathers 1 (take it), 2 (pass) or 9
		/// (repeat), answered against the offer's <paramref name="token"/>.
		/// </summary>
		Task<bool> SendShiftOfferCallAsync(string phoneNumber, string token);

		/// <summary>
		/// Places a Twilio voice call for an emergency recall or deployment poll (Shifts SM5): the call reads the message and gathers 1
		/// (coming, then the minutes), 2 (can't) or 9 (repeat), answered against the recall response's <paramref name="token"/>.
		/// </summary>
		Task<bool> SendRecallCallAsync(string phoneNumber, string token);
	}
}
