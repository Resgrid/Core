using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using RabbitMQ.Client;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Providers.Bus.Rabbit;

namespace Resgrid.Tests.Providers
{
	[TestFixture]
	public class RabbitInboundEventProviderTests
	{
		private static byte[] PersonnelStatusBody(int departmentId = 1, string itemId = "42")
		{
			var json = JsonConvert.SerializeObject(new EventingMessage
			{
				DepartmentId = departmentId,
				Type = (int)EventingTypes.PersonnelStatusUpdated,
				ItemId = itemId
			});
			return Encoding.UTF8.GetBytes(json);
		}

		private static (Mock<IChannel> Channel, Func<IAsyncBasicConsumer> CapturedConsumer, Action<bool> SetOpen) CreateMockChannel(
			string queueName = "EventingWeb",
			Exception exchangeDeclareException = null,
			Exception basicConsumeException = null,
			Func<ValueTask> onDisposeAsync = null)
		{
			var isOpen = true;
			IAsyncBasicConsumer captured = null;
			var channel = new Mock<IChannel>();

			channel.SetupGet(c => c.IsOpen).Returns(() => isOpen);

			var exchangeSetup = channel.Setup(c => c.ExchangeDeclareAsync(
				It.IsAny<string>(),
				It.IsAny<string>(),
				It.IsAny<bool>(),
				It.IsAny<bool>(),
				It.IsAny<IDictionary<string, object>>(),
				It.IsAny<bool>(),
				It.IsAny<bool>(),
				It.IsAny<CancellationToken>()));
			if (exchangeDeclareException != null)
				exchangeSetup.ThrowsAsync(exchangeDeclareException);
			else
				exchangeSetup.Returns(Task.CompletedTask);

			channel.Setup(c => c.QueueDeclareAsync(
					It.IsAny<string>(),
					It.IsAny<bool>(),
					It.IsAny<bool>(),
					It.IsAny<bool>(),
					It.IsAny<IDictionary<string, object>>(),
					It.IsAny<bool>(),
					It.IsAny<bool>(),
					It.IsAny<CancellationToken>()))
				.ReturnsAsync(new QueueDeclareOk(queueName, 0, 0));

			channel.Setup(c => c.QueueBindAsync(
					It.IsAny<string>(),
					It.IsAny<string>(),
					It.IsAny<string>(),
					It.IsAny<IDictionary<string, object>>(),
					It.IsAny<bool>(),
					It.IsAny<CancellationToken>()))
				.Returns(Task.CompletedTask);

			var consumeSetup = channel.Setup(c => c.BasicConsumeAsync(
				It.IsAny<string>(),
				It.IsAny<bool>(),
				It.IsAny<string>(),
				It.IsAny<bool>(),
				It.IsAny<bool>(),
				It.IsAny<IDictionary<string, object>>(),
				It.IsAny<IAsyncBasicConsumer>(),
				It.IsAny<CancellationToken>()));
			if (basicConsumeException != null)
			{
				consumeSetup.ThrowsAsync(basicConsumeException);
			}
			else
			{
				consumeSetup
					.Callback<string, bool, string, bool, bool, IDictionary<string, object>, IAsyncBasicConsumer, CancellationToken>(
						(_, _, _, _, _, _, consumer, _) => captured = consumer)
					.ReturnsAsync("ctag-1");
			}

			channel.Setup(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Returns(ValueTask.CompletedTask);
			channel.Setup(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Returns(ValueTask.CompletedTask);

			channel.Setup(c => c.DisposeAsync()).Returns(() =>
			{
				if (onDisposeAsync != null)
					return onDisposeAsync();

				isOpen = false;
				return ValueTask.CompletedTask;
			});

			return (channel, () => captured, open => isOpen = open);
		}

		private static Task DeliverAsync(IAsyncBasicConsumer consumer, ulong deliveryTag, byte[] body) =>
			consumer.HandleBasicDeliverAsync(
				"ctag-1",
				deliveryTag,
				false,
				"EventingTopic",
				"",
				new BasicProperties(),
				body,
				CancellationToken.None);

		[Test]
		public async Task Start_disposes_channel_and_reports_disconnected_when_exchange_declare_fails()
		{
			var (channel, _, _) = CreateMockChannel(exchangeDeclareException: new TimeoutException("exchange declare timed out"));
			var connection = new Mock<IConnection>();
			connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(channel.Object);

			var provider = new RabbitInboundEventProvider(_ => Task.FromResult(connection.Object));

			await provider.Start("Eventing-Web", "EventingWeb");

			provider.IsConnected().Should().BeFalse("a half-initialized channel without an exchange or consumer must not appear healthy to the watchdog");
			channel.Verify(c => c.DisposeAsync(), Times.Once);
			channel.Verify(c => c.BasicConsumeAsync(
				It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
				It.IsAny<IDictionary<string, object>>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Start_disposes_channel_and_rethrows_when_consumer_registration_fails()
		{
			var (channel, _, _) = CreateMockChannel(basicConsumeException: new IOException("consume failed"));
			var connection = new Mock<IConnection>();
			connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(channel.Object);

			var provider = new RabbitInboundEventProvider(_ => Task.FromResult(connection.Object));

			Func<Task> act = () => provider.Start("Eventing-Web", "EventingWeb");
			await act.Should().ThrowAsync<IOException>().WithMessage("consume failed");

			provider.IsConnected().Should().BeFalse();
			channel.Verify(c => c.DisposeAsync(), Times.Once);
		}

		[Test]
		public async Task In_flight_delivery_does_not_ack_replacement_channel_after_restart()
		{
			var (channel1, getConsumer1, _) = CreateMockChannel();
			var (channel2, _, _) = CreateMockChannel();
			var connection = new Mock<IConnection>();
			connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(channel1.Object)
				.ReturnsAsync(channel2.Object);

			var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

			var provider = new RabbitInboundEventProvider(_ => Task.FromResult(connection.Object));
			provider.ProcessPersonnelStatusChanged = async (_, _) =>
			{
				entered.TrySetResult(true);
				await release.Task;
			};

			await provider.Start("Eventing-Web", "EventingWeb");
			var consumer1 = getConsumer1();
			consumer1.Should().NotBeNull();

			var deliveryTask = DeliverAsync(consumer1, deliveryTag: 42, PersonnelStatusBody());
			await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

			// Watchdog restarts the consumer on a fresh channel while channel1's delivery is still in flight.
			await provider.Start("Eventing-Web", "EventingWeb");
			provider.IsConnected().Should().BeTrue();

			release.TrySetResult(true);
			await deliveryTask.WaitAsync(TimeSpan.FromSeconds(5));

			channel2.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never,
				"channel1's delivery tag does not exist on channel2 and acking it on channel2 would close the new channel");
			channel2.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
			channel1.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never,
				"channel1 was already closed during restart");
		}

		[Test]
		public async Task In_flight_delivery_does_not_nack_replacement_channel_when_handler_fails_after_restart()
		{
			var (channel1, getConsumer1, _) = CreateMockChannel();
			var (channel2, _, _) = CreateMockChannel();
			var connection = new Mock<IConnection>();
			connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(channel1.Object)
				.ReturnsAsync(channel2.Object);

			var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

			var provider = new RabbitInboundEventProvider(_ => Task.FromResult(connection.Object));
			provider.ProcessPersonnelStatusChanged = async (_, _) =>
			{
				entered.TrySetResult(true);
				await release.Task;
				throw new InvalidOperationException("handler failed");
			};

			await provider.Start("Eventing-Web", "EventingWeb");
			var consumer1 = getConsumer1();
			consumer1.Should().NotBeNull();

			var deliveryTask = DeliverAsync(consumer1, deliveryTag: 77, PersonnelStatusBody());
			await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

			await provider.Start("Eventing-Web", "EventingWeb");

			release.TrySetResult(true);
			await deliveryTask.WaitAsync(TimeSpan.FromSeconds(5));

			channel2.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never,
				"channel1's failed delivery must not nack channel2");
			channel2.Verify(c => c.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
			channel1.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never,
				"channel1 was already closed during restart");
		}

		[Test]
		public async Task In_flight_delivery_acks_its_own_open_channel_even_after_provider_clears_active_channel_field()
		{
			var disposeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var allowDisposeToFinish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

			Action<bool> setOpen = null;
			var (channel1, getConsumer1, setChannelOpen) = CreateMockChannel(onDisposeAsync: async () =>
			{
				disposeEntered.TrySetResult(true);
				await allowDisposeToFinish.Task;
				setOpen(false);
			});
			setOpen = setChannelOpen;

			var connection = new Mock<IConnection>();
			connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(channel1.Object);

			var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

			var provider = new RabbitInboundEventProvider(_ => Task.FromResult(connection.Object));
			provider.ProcessPersonnelStatusChanged = async (_, _) =>
			{
				entered.TrySetResult(true);
				await release.Task;
			};

			await provider.Start("Eventing-Web", "EventingWeb");
			var consumer1 = getConsumer1();

			var deliveryTask = DeliverAsync(consumer1, deliveryTag: 99, PersonnelStatusBody());
			await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

			// DisposeAsync immediately nulls the _channel field before awaiting channel1.DisposeAsync().
			var disposeTask = provider.DisposeAsync().AsTask();
			await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
			provider.IsConnected().Should().BeFalse();

			release.TrySetResult(true);
			await deliveryTask.WaitAsync(TimeSpan.FromSeconds(5));

			allowDisposeToFinish.TrySetResult(true);
			await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

			channel1.Verify(c => c.BasicAckAsync(99, false, It.IsAny<CancellationToken>()), Times.Once,
				"the callback must use its captured channel reference rather than the nulled _channel field");
			channel1.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Ack_failure_after_successful_handler_does_not_nack_the_message()
		{
			var (channel, getConsumer, _) = CreateMockChannel();
			channel.Setup(c => c.BasicAckAsync(55, false, It.IsAny<CancellationToken>()))
				.Throws(new IOException("channel closed during ack"));

			var connection = new Mock<IConnection>();
			connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(channel.Object);

			var handled = false;
			var provider = new RabbitInboundEventProvider(_ => Task.FromResult(connection.Object));
			provider.ProcessPersonnelStatusChanged = (_, _) =>
			{
				handled = true;
				return Task.CompletedTask;
			};

			await provider.Start("Eventing-Web", "EventingWeb");
			await DeliverAsync(getConsumer(), deliveryTag: 55, PersonnelStatusBody());

			handled.Should().BeTrue();
			channel.Verify(c => c.BasicAckAsync(55, false, It.IsAny<CancellationToken>()), Times.Once);
			channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never,
				"an ack error on a message that already succeeded must not send a nack");
		}

		[Test]
		public async Task Handler_success_acks_and_handler_exception_nacks_on_the_active_channel()
		{
			var (channel, getConsumer, _) = CreateMockChannel();
			var connection = new Mock<IConnection>();
			connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(channel.Object);

			var shouldThrow = false;
			var provider = new RabbitInboundEventProvider(_ => Task.FromResult(connection.Object));
			provider.ProcessPersonnelStatusChanged = (_, _) =>
				shouldThrow ? Task.FromException(new InvalidOperationException("boom")) : Task.CompletedTask;

			await provider.Start("Eventing-Web", "EventingWeb");
			var consumer = getConsumer();

			await DeliverAsync(consumer, deliveryTag: 10, PersonnelStatusBody());
			channel.Verify(c => c.BasicAckAsync(10, false, It.IsAny<CancellationToken>()), Times.Once);
			channel.Verify(c => c.BasicNackAsync(10, false, false, It.IsAny<CancellationToken>()), Times.Never);

			shouldThrow = true;
			await DeliverAsync(consumer, deliveryTag: 11, PersonnelStatusBody());
			channel.Verify(c => c.BasicNackAsync(11, false, false, It.IsAny<CancellationToken>()), Times.Once);
			channel.Verify(c => c.BasicAckAsync(11, false, It.IsAny<CancellationToken>()), Times.Never);
		}
	}
}
