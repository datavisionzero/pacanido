"""Unit tests for the LAN discovery settings. Needs no zeroconf package and no network."""

import importlib.util
import ipaddress
import pathlib
import unittest
from unittest import mock

path = pathlib.Path(__file__).resolve().parent.parent / "deploy" / "discovery" / "advertise.py"
spec = importlib.util.spec_from_file_location("advertise", path)
advertise = importlib.util.module_from_spec(spec)
spec.loader.exec_module(advertise)


class SettingsTests(unittest.TestCase):
    def test_defaults_need_no_configuration(self):
        settings = advertise.Settings({}, "DS920.local")
        self.assertTrue(settings.enabled)
        self.assertEqual(settings.name, "DS920")
        self.assertEqual(settings.port, 8080)
        self.assertIsNone(settings.address)
        self.assertEqual(settings.properties, {"scheme": "http", "path": "/api/discovery"})

    def test_empty_values_from_compose_mean_automatic(self):
        env = {"PACANIDO_DISCOVERY": "", "PACANIDO_DISCOVERY_IP": "", "PACANIDO_DISCOVERY_NAME": " ",
               "PACANIDO_DISCOVERY_PORT": "", "PACANIDO_DISCOVERY_TLS_HOST": ""}
        settings = advertise.Settings(env, "nas")
        self.assertTrue(settings.enabled)
        self.assertEqual((settings.name, settings.port, settings.address), ("nas", 8080, None))

    def test_overrides(self):
        settings = advertise.Settings({"PACANIDO_DISCOVERY_IP": "192.168.1.50", "PACANIDO_DISCOVERY_NAME": "Living room",
                                       "PACANIDO_DISCOVERY_PORT": "9090"}, "nas")
        self.assertEqual(settings.address, ipaddress.IPv4Address("192.168.1.50"))
        self.assertEqual(settings.current_address(), ipaddress.IPv4Address("192.168.1.50"))
        self.assertEqual((settings.name, settings.port), ("Living room", 9090))

    def test_https_defaults_to_port_443(self):
        settings = advertise.Settings({"PACANIDO_DISCOVERY_TLS_HOST": "media.example"}, "nas")
        self.assertEqual(settings.port, 443)
        self.assertEqual(settings.properties["tlsHost"], "media.example")
        self.assertEqual(settings.properties["scheme"], "https")

    def test_off(self):
        for value in ("off", "OFF", "false", "0"):
            self.assertFalse(advertise.Settings({"PACANIDO_DISCOVERY": value}, "nas").enabled)

    def test_invalid_settings_are_explained(self):
        for env in ({"PACANIDO_DISCOVERY_PORT": "0"}, {"PACANIDO_DISCOVERY_PORT": "http"},
                    {"PACANIDO_DISCOVERY_IP": "nas.local"}, {"PACANIDO_DISCOVERY_IP": "127.0.0.1"},
                    {"PACANIDO_DISCOVERY_IP": "8.8.8.8"}):
            with self.assertRaises(ValueError):
                advertise.Settings(env, "nas")


class NameTests(unittest.TestCase):
    def test_name_falls_back_and_fits_dns_sd(self):
        self.assertEqual(advertise.instance_name(None, ""), "Pacanido")
        self.assertEqual(advertise.instance_name("", "ugreen-nas.fritz.box"), "ugreen-nas")
        long = advertise.instance_name("Wohnzimmer-Medienserver " + "ä" * 40, "nas")
        self.assertLessEqual(len(long.encode()), 63)
        self.assertTrue(long.startswith("Wohnzimmer"))


class AddressTests(unittest.TestCase):
    def detected(self, address):
        probe = mock.MagicMock()
        probe.getsockname.return_value = (address, 50000)
        with mock.patch.object(advertise.socket, "socket", return_value=probe):
            return advertise.detect_address()

    def test_private_default_route_address_is_used(self):
        self.assertEqual(self.detected("192.168.1.50"), ipaddress.IPv4Address("192.168.1.50"))
        self.assertEqual(self.detected("10.0.0.7"), ipaddress.IPv4Address("10.0.0.7"))

    def test_public_loopback_and_link_local_addresses_are_ignored(self):
        for address in ("8.8.8.8", "127.0.0.1", "169.254.10.1", "0.0.0.0"):
            self.assertIsNone(self.detected(address))

    def test_no_route(self):
        probe = mock.MagicMock()
        probe.connect.side_effect = OSError("Network is unreachable")
        with mock.patch.object(advertise.socket, "socket", return_value=probe):
            self.assertIsNone(advertise.detect_address())


if __name__ == "__main__":
    unittest.main()
