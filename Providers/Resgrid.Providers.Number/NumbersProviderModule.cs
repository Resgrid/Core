using Autofac;
using System;
using System.Net.Http;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;

namespace Resgrid.Providers.NumberProvider
{
	public class NumbersProviderModule : Module
	{
		protected override void Load(ContainerBuilder builder)
		{
			builder.RegisterType<NumberProviderFactory>().As<INumberProvider>().InstancePerLifetimeScope();
			builder.RegisterType<TextMessageProvider>().As<ITextMessageProvider>().InstancePerLifetimeScope();
			builder.RegisterType<OutboundVoiceProvider>().As<IOutboundVoiceProvider>().InstancePerLifetimeScope();
			// Intake SMS conversations (plan §8): texts from the master number with the carrier message id for the delivery log.
			const string intakeSmsClient = "IntakeSms";
			builder.Register(_ => new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }))
				.Named<HttpClient>(intakeSmsClient).SingleInstance();
			builder.Register(context => new IntakeSmsProvider(context.ResolveNamed<HttpClient>(intakeSmsClient),
				context.ResolveOptional<IHostedDispatchUsage>())).As<IIntakeSmsProvider>().InstancePerLifetimeScope();
			// Dispatcher desk voice (M0324): rings dispatchers' phones and redirects held callers; no message content, so no ADP decorator.
			builder.RegisterType<DispatcherVoiceProvider>().As<IDispatcherVoiceProvider>().InstancePerLifetimeScope();
			builder.RegisterType<VoiceRecordingProvider>().As<IVoiceRecordingProvider>().InstancePerLifetimeScope();

			// ADP outbound net (plan 7.5). SMS is scrubbed in place; voice is rebuilt through the
			// protected projection, because a prompt read aloud as "REDACTED" helps nobody.
			builder.RegisterDecorator<ProtectedTextMessageProviderDecorator, ITextMessageProvider>();
			builder.RegisterDecorator<ProtectedOutboundVoiceProviderDecorator, IOutboundVoiceProvider>();

			builder.RegisterType<PhoneNumberProcesserProvider>().As<IPhoneNumberProcesserProvider>().SingleInstance();
		}
	}
}
