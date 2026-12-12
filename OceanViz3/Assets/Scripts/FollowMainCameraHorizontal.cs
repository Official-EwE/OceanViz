using UnityEngine;

/// <summary>
/// Makes a GameObject follow the main camera's horizontal position while maintaining its own vertical position.
/// This is used by the water surface to keep hight mesh tesselation close to the camera.
/// </summary>
public class FollowMainCameraHorizontal : MonoBehaviour
{
    private Transform mainCamera;
    
    private void Start()
    {
        // Found by tag, not Camera.main: Terrain Preview switches the main camera off while a new location builds.
        GameObject mainCameraObject = GameObject.FindWithTag("MainCamera");
        Debug.Assert(mainCameraObject != null, "FollowMainCameraHorizontal requires a camera tagged MainCamera.");
        mainCamera = mainCameraObject.transform;
    }
    
    /// <summary>
    /// Updates the GameObject's position each frame to match the main camera's horizontal position.
    /// The Y (vertical) position of the GameObject remains unchanged.
    /// </summary>
    private void Update()
    {
        // Copy only the X and Z positions from the main camera
        Vector3 newPosition = new Vector3(
            mainCamera.position.x,
            transform.position.y, // Keep the original Y position
            mainCamera.position.z
        );
        
        // Apply the new position to this GameObject
        transform.position = newPosition;
    }
}