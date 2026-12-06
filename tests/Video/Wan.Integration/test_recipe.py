"""CPU regression for Wan sampler precision and first-frame conditioning.

Run with the production engine on PYTHONPATH and Diffusers 0.35.1 installed.
"""
import json
import unittest
from types import SimpleNamespace
from unittest.mock import patch

import torch
from diffusers import FlowMatchEulerDiscreteScheduler

import wan_engine


class SamplerTests(unittest.TestCase):
    def compare_with_upstream(self, use_start_image):
        steps, seed = 4, 72121
        shape = (1, 48, 2, 2, 2)
        dtype = torch.bfloat16
        z = torch.randn(shape, generator=torch.Generator("cpu").manual_seed(seed))
        start = torch.linspace(-0.9, 0.9, 192).reshape(1, 48, 1, 2, 2)
        params = dict(prompt="lantern", seed=seed, width=32, height=32, frames=5, fps=8, steps=steps)
        if use_start_image:
            params["startFrame"] = "provided-in-memory"
        ck = SimpleNamespace(device="cpu", dtype=dtype, metadata={
            "vae/config.json": json.dumps({"latents_mean": [0] * 48, "latents_std": [1] * 48})
        })
        scheduler = FlowMatchEulerDiscreteScheduler(num_train_timesteps=1000, shift=5)
        scheduler.set_timesteps(sigmas=[1., .75, .5, .25], device="cpu")
        output = torch.linspace(-1.125, 1.875, z.numel()).reshape(shape).to(dtype)
        flow_pair = torch.cat([output, output.flip([1]) * .37])
        positive, negative = flow_pair.chunk(2)
        expected_inputs = []
        for t in scheduler.timesteps:
            latent_input = z.float().clone()
            if use_start_image:
                latent_input[:, :, :1] = start
            expected_inputs.append(latent_input.to(dtype))
            z = scheduler.step(negative + 5. * (positive - negative), t, z, return_dict=False)[0]
        expected = z.float()
        if use_start_image:
            expected[:, :, :1] = start
        checked = []
        def predict(batch, timestep, prompt, checkpoint):
            torch.testing.assert_close(batch[:1], expected_inputs[len(checked)], rtol=0, atol=0)
            if use_start_image:
                self.assertTrue(torch.all(timestep[:, :1] == 0))
            checked.append(True)
            return flow_pair
        def decode(latents):
            torch.testing.assert_close(latents, expected, rtol=0, atol=0)
            return torch.zeros(1, 3, 5, 32, 32)
        vae = SimpleNamespace(encode_image=lambda image: start, decode=decode)
        with patch.object(wan_engine, "encode", return_value=torch.zeros(1, 1, 1)), \
             patch.object(wan_engine, "predict", side_effect=predict), \
             patch.object(wan_engine, "VideoAutoencoder", return_value=vae):
            wan_engine.generate(params, ck, torch.zeros(1, 3, 32, 32) if use_start_image else None)
        self.assertEqual(steps, len(checked))

    def test_cfg_and_scheduler_round_like_upstream(self):
        self.compare_with_upstream(False)

    def test_start_image_latent_is_restored_in_fp32(self):
        self.compare_with_upstream(True)


if __name__ == "__main__":
    unittest.main()
