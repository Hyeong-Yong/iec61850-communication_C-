using System;

using IEC61850.SV.Subscriber;
using IEC61850.Common;
using System.Threading;

namespace sv_subscriber {
    class MainClass {
        private static void svUpdateListener(SVSubscriber subscriber, object parameter, SVSubscriberASDU asdu) {
            Console.WriteLine("RECV ASDU:");

            string svID = asdu.GetSvId();

            if (svID != null)
                Console.WriteLine("  svID=" + svID);

            Console.WriteLine("  smpCnt: " + asdu.GetSmpCnt());
            Console.WriteLine("  confRev: " + asdu.GetConfRev());

            if (asdu.GetDataSize() >= 8) {
                Console.WriteLine("  DATA[0]: " + asdu.GetFLOAT32(0));
                Console.WriteLine("  DATA[1]: " + asdu.GetFLOAT32(4));
            }

            if (asdu.GetDataSize() >= 16) {
                Console.WriteLine("  DATA[2]: " + asdu.GetTimestamp(8).AsDateTime().ToString());
            }

        }

        public static void Main(string[] args) {
            Console.WriteLine("Starting SV subscriber");

            SVReceiver receiver = new SVReceiver();

            receiver.DisableDestAddrCheck();
            

            //receiver.SetInterfaceId("이더넷");
            receiver.SetInterfaceId("\\Device\\NPF_{9EEDCC1B-84E3-4B10-AD70-98B0FDBE837B}");
            //receiver.SetInterfaceId("{9EEDCC1B-84E3-4B10-AD70-98B0FDBE837B}");
            //receiver.SetInterfaceId("9EEDCC1B-84E3-4B10-AD70-98B0FDBE837B");
            byte[] macAddr = { 0x01, 0x0c, 0xcd, 0x04, 0x00, 0x01 };

            ushort appId = 0x4000;

            //SVSubscriber subscriber = new SVSubscriber(macAddr, appId);
            SVSubscriber subscriber = new SVSubscriber(null, appId);

            subscriber.SetListener(svUpdateListener, null);

            receiver.AddSubscriber(subscriber);

            receiver.Start();
            Console.WriteLine("IsRunning = " + receiver.IsRunning());

            if (receiver.IsRunning()) {

                bool running = true;

                /* run until Ctrl-C is pressed */
                Console.CancelKeyPress += delegate (object? sender, ConsoleCancelEventArgs e) {
                    e.Cancel = true;
                    running = false;
                };

                subscriber.SetListener(svUpdateListener, null);
                while (running) {

                    Thread.Sleep(100);
                }

                receiver.Stop();
            }
            else
                Console.WriteLine("Failed to start SV receiver. Running as root?");

            receiver.Dispose();

        }
    }
}
